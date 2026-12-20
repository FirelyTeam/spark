/* 
 * Copyright (c) 2016-2018, Firely <info@fire.ly>
 * Copyright (c) 2018-2025, Incendi <info@incendi.no>
 * 
 * SPDX-License-Identifier: BSD-3-Clause
 */

using Hl7.Fhir.FhirPath;
using Hl7.Fhir.Model;
using Spark.Engine.Core;
using Spark.Engine.Extensions;
using Spark.Engine.Interfaces;
using Spark.Engine.Search;
using Spark.Engine.Store.Interfaces;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SearchParameter = Spark.Engine.Model.SearchParameter;

namespace Spark.Engine.Service.FhirServiceExtensions;

internal class SnapshotPaginationService : ISnapshotPagination
{
    private readonly IFhirIndex _fhirIndex;
    private readonly IFhirStore _fhirStore;
    private readonly ITransfer _transfer;
    private readonly ILocalhost _localhost;
    private readonly ISnapshotPaginationCalculator _snapshotPaginationCalculator;
    private readonly Snapshot _snapshot;
    private readonly IFhirModel _fhirModel;
    private readonly ResourceResolver _resourceResolver;
    private readonly int _includeIterationDepth;

    public SnapshotPaginationService(
        IFhirIndex fhirIndex,
        IFhirStore fhirStore,
        ITransfer transfer,
        ILocalhost localhost,
        ISnapshotPaginationCalculator snapshotPaginationCalculator,
        Snapshot snapshot,
        IFhirModel fhirModel,
        ResourceResolver resourceResolver,
        int includeIterationDepth = SearchSettings.DefaultIncludeIterationDepth
    )
    {
        _fhirIndex = fhirIndex ?? throw new ArgumentNullException(nameof(fhirIndex));
        _fhirStore = fhirStore ?? throw new ArgumentNullException(nameof(fhirStore));
        _transfer = transfer ?? throw new ArgumentNullException(nameof(transfer));
        _localhost = localhost ?? throw new ArgumentNullException(nameof(localhost));
        _snapshotPaginationCalculator = snapshotPaginationCalculator ?? throw new ArgumentNullException(nameof(snapshotPaginationCalculator));
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        _fhirModel = fhirModel ?? throw new ArgumentNullException(nameof(fhirModel));
        // FIXME: Throw ArgumentNullException when we have removed the Obsolete constructor in SnapshotPaginationProvider.
        _resourceResolver = resourceResolver;
        _includeIterationDepth = Math.Max(1, includeIterationDepth);

        ElementNavFhirExtensions.PrepareFhirSymbolTableFunctions();
    }

    public async Task<Bundle> GetPageAsync(int? index = null, Action<Entry> transformElement = null)
    {
        if (_snapshot == null)
            throw Error.NotFound("There is no paged snapshot");

        if (!_snapshot.InRange(index ?? 0))
        {
            throw Error.NotFound(
                "The specified index lies outside the range of available results ({0}) in snapshot {1}",
                _snapshot.Keys.Count(), _snapshot.Id);
        }

        return await CreateBundleAsync(index).ConfigureAwait(false);
    }

    private async Task<Bundle> CreateBundleAsync(int? offset = null)
    {
        var bundle = new Bundle
        {
            Type = _snapshot.Type,
            Total = _snapshot.Count,
            Id = Guid.NewGuid().ToString()
        };

        if (_snapshot.IsCountOnly)
        {
            bundle.SelfLink = _localhost.Absolute(new Uri(_snapshot.FeedSelfLink, UriKind.RelativeOrAbsolute));
            return bundle;
        }

        var keys = _snapshotPaginationCalculator.GetKeysForPage(_snapshot, offset).ToArray();
        var entries = (await _fhirStore.GetAsync(keys, _snapshot.Elements).ConfigureAwait(false)).ToList();
        entries = SortEntriesBySnapshotKeys(entries, keys);

        await AppendIncludeEntriesAsync(entries).ConfigureAwait(false);

        _transfer.Externalize(entries);
        bundle.Append(entries);
        SetSearchEntryModes(bundle, entries, keys);

        if (offset is null or 0 && _snapshot.Outcome != null)
            bundle.AppendOutcome(_snapshot.Outcome);

        BuildLinks(bundle, offset);

        return bundle;
    }

    public static List<Entry> SortEntriesBySnapshotKeys(IEnumerable<Entry> entries, IKey[] keys)
    {
        var keyOrder = keys
            .Select((key, index) => new { Key = key.ToOperationPath(), Index = index })
            .ToDictionary(item => item.Key, item => item.Index);
        return entries
            .OrderBy(entry => keyOrder.GetValueOrDefault(entry.Key.ToOperationPath(), int.MaxValue))
            .ToList();
    }

    /// <summary>
    /// Tags the entries of a searchset Bundle with their search mode, per https://hl7.org/fhir/search.html#revinclude:
    /// "match" for entries found by the search itself, "include" for entries added via _include/_revinclude. If a
    /// resource is both a match and an inclusion, match takes precedence.
    /// </summary>
    private static void SetSearchEntryModes(Bundle bundle, IReadOnlyList<Entry> entries, IKey[] matchKeys)
    {
        if (bundle.Type != Bundle.BundleType.Searchset)
            return;

        var matchKeyPaths = new HashSet<string>(matchKeys.Select(key => key.ToOperationPath()));

        // Bundle.Append(IEnumerable<Entry>) added exactly one component per entry, in order,
        // so bundle.Entry aligns with entries (OperationOutcome entries are appended after this call).
        for (var i = 0; i < entries.Count; i++)
        {
            var mode = matchKeyPaths.Contains(entries[i].Key.ToOperationPath())
                ? Bundle.SearchEntryMode.Match
                : Bundle.SearchEntryMode.Include;
            bundle.Entry[i].Search = new Bundle.SearchComponent { Mode = mode };
        }
    }

    private static string GetResourceIdentity(Entry entry)
    {
        return GetResourceIdentity(entry.Key);
    }

    private static string GetResourceIdentity(IKey key)
    {
        return $"{key.TypeName}/{key.ResourceId}";
    }

    private static bool IsIterate(string directive)
    {
        return directive.StartsWith(Snapshot.IteratePrefix, StringComparison.Ordinal);
    }

    private static string StripIterateMarker(string directive)
    {
        return IsIterate(directive) ? directive[Snapshot.IteratePrefix.Length..] : directive;
    }

    /// <summary>
    /// Appends the resources brought in by _include and _revinclude to the entries of the page. A plain directive
    /// applies one level deep to the search matches. A directive carrying the :iterate marker then chains over
    /// the results of all directives together: the iterating passes run in shared rounds, each round fed by each
    /// resource the previous round added, in either direction, up to the configured iteration depth. Per
    /// https://hl7.org/fhir/search.html#modifieriterate, the :iterate modifier indicates that "an inclusion
    /// directive should be applied to an included resource instead of the matching resource", and per
    /// https://hl7.org/fhir/search.html#revinclude an iterated include follows references "to any other
    /// included observation" - each pass is fed by what the previous pass included, across all directives,
    /// not by what the same directive found.
    ///
    /// Each resource occurs once in a searchset Bundle, so a single seen-guard over resource identity (Type/id)
    /// both keeps the rounds terminating when references form cycles and decides which directive wins. Identity
    /// is used because _include references and reverse index entries are resolved without a version, and a store
    /// hands out fresh Entry instances for each read. The first occurrence wins, so a resource that is both a
    /// match and an inclusion remains a match.
    /// </summary>
    private async Task AppendIncludeEntriesAsync(List<Entry> entries)
    {
        IReadOnlyList<string> includes = _snapshot.Includes ?? [];
        IReadOnlyList<string> reverseIncludes = _snapshot.ReverseIncludes ?? [];
        if (includes.Count == 0 && reverseIncludes.Count == 0)
            return;

        // Only searchset snapshots ever carry include directives, so deduplication always applies here.
        HashSet<string> present = [.. entries.Select(GetResourceIdentity)];
        bool IsNew(IKey key) => present.Add(GetResourceIdentity(key));

        // Non-iterating directives apply once, against the search matches only: _revinclude finds resources
        // referring to the resources found by the search itself, not to resources brought in by _include.
        List<Entry> additions = [];

        foreach (string include in includes.Where(include => !IsIterate(include)))
        {
            IncludeDirective directive = ParseIncludeDirective(include);
            if (directive == null)
                continue;

            List<IKey> identifiers = [.. GetIncludeKeys(entries, directive).Where(IsNew)];
            if (identifiers.Count > 0)
            {
                additions.AddRange((await _fhirStore.GetAsync(identifiers).ConfigureAwait(false)).ToList());
            }
        }

        List<IKey> matchKeys = [.. entries.Select(entry => entry.Key)];
        foreach (string revInclude in reverseIncludes.Where(revInclude => !IsIterate(revInclude)))
        {
            IEnumerable<IKey> found = await GetReverseIncludeKeysAsync(matchKeys, [revInclude]).ConfigureAwait(false);
            List<IKey> identifiers = [.. found.Where(IsNew)];
            if (identifiers.Count > 0)
            {
                additions.AddRange((await _fhirStore.GetAsync(identifiers).ConfigureAwait(false)).ToList());
            }
        }

        entries.AddRange(additions);

        List<string> iterateRevDirectives = reverseIncludes.Where(IsIterate).Select(StripIterateMarker).ToList();
        List<IncludeDirective> iterateIncludeDirectives =
        [
            .. includes
                .Where(IsIterate)
                .Select(ParseIncludeDirective)
                .Where(directive => directive != null)
        ];

        if (iterateIncludeDirectives.Count == 0 && iterateRevDirectives.Count == 0)
            return;

        // The first round iterates over the matches and the additions of the plain directives; each later round
        // iterates over what the previous round added.
        List<Entry> frontier = [.. entries];
        for (int round = 0; round < _includeIterationDepth && frontier.Count > 0; round++)
        {
            var candidates = new List<IKey>();

            foreach (IncludeDirective directive in iterateIncludeDirectives)
            {
                candidates.AddRange(GetIncludeKeys(frontier, directive));
            }

            if (iterateRevDirectives.Count > 0)
            {
                candidates.AddRange(await GetReverseIncludeKeysAsync(
                    [.. frontier.Select(entry => entry.Key)], iterateRevDirectives).ConfigureAwait(false));
            }

            List<IKey> identifiers = [.. candidates.Where(IsNew)];
            if (identifiers.Count == 0)
                break;

            frontier = [.. await _fhirStore.GetAsync(identifiers).ConfigureAwait(false)];
            entries.AddRange(frontier);
        }
    }

    /// <summary>
    /// Collects the resources referenced by the directive's search parameter from the resources of the frontier
    /// entries. A directive may name a target type, "a specific resource type (for when a search parameter refers
    /// to references of multiple types)" (https://hl7.org/fhir/search.html#revinclude); it then follows only the
    /// references of that type.
    /// </summary>
    private IEnumerable<IKey> GetIncludeKeys(IEnumerable<Entry> frontier, IncludeDirective directive)
    {
        IEnumerable<Resource> resources = frontier.GetResources();
        IEnumerable<string> references = _resourceResolver == null
            ? resources.GetReferences(directive.SearchParameter.Path)
            : resources.SelectMany(resource => GetIncludeReferences(resource, [directive.SearchParameter]));

        return references
            .Select(Key.ParseOperationPath)
            .Where(key => directive.TargetType is null || key.TypeName == directive.TargetType);
    }

    /// <summary>
    /// Asks the index which resources refer to the frontier through the reverse include parameters of the given
    /// directives. The index understands the plain Type:parameter form; the :iterate marker has been stripped.
    /// </summary>
    private async Task<IEnumerable<IKey>> GetReverseIncludeKeysAsync(IList<IKey> frontier, IList<string> directives)
    {
        SearchResults searchResults = await _fhirIndex.GetReverseIncludesAsync(frontier, directives).ConfigureAwait(false);
        return searchResults.Select(IKey (reference) => Key.ParseOperationPath(reference));
    }

    private void BuildLinks(Bundle bundle, int? offset = null)
    {
        bundle.SelfLink = offset == null
            ? _localhost.Absolute(new Uri(_snapshot.FeedSelfLink, UriKind.RelativeOrAbsolute))
            : BuildSnapshotPageLink(offset);
        bundle.FirstLink = BuildSnapshotPageLink(0);
        bundle.LastLink = BuildSnapshotPageLink(_snapshotPaginationCalculator.GetIndexForLastPage(_snapshot));

        int? previousPageIndex = _snapshotPaginationCalculator.GetIndexForPreviousPage(_snapshot, offset);
        if (previousPageIndex != null)
        {
            bundle.PreviousLink = BuildSnapshotPageLink(previousPageIndex);
        }

        int? nextPageIndex = _snapshotPaginationCalculator.GetIndexForNextPage(_snapshot, offset);
        if (nextPageIndex != null)
        {
            bundle.NextLink = BuildSnapshotPageLink(nextPageIndex);
        }
    }

    private Uri BuildSnapshotPageLink(int? offset)
    {
        if (offset == null)
            return null;

        var baseUrl = string.IsNullOrEmpty(_snapshot.Id)
            ?
            // Stateless pagination
            new Uri(_snapshot.FeedSelfLink)
            :
            // Stateful pagination
            _localhost.Absolute(new Uri(FhirRestOp.Snapshot, UriKind.Relative))
                .AddParam(FhirParameter.SnapshotId, _snapshot.Id);

        return baseUrl.AddParam(FhirParameter.Offset, offset.ToString());
    }

    /// <summary>
    /// Splits an include directive into "[resource]:[parameter]:[targetType]"
    /// (https://hl7.org/fhir/search.html#revinclude) and resolves the search parameter; null when the parameter
    /// does not exist. The targetType is optional.
    /// </summary>
    private IncludeDirective ParseIncludeDirective(string include)
    {
        string[] include_ = StripIterateMarker(include).Split(':');
        var resource = include_.FirstOrDefault();
        var parameterName = include_.Skip(1).FirstOrDefault();
        var searchParameter = _fhirModel.SearchParameters
            .FirstOrDefault(parameter =>
                parameter.Resource == resource && parameter.Name == parameterName
            );
        if (searchParameter == null)
            return null;

        string targetType = include_.Length > 2 && include_[2].Length > 0 ? include_[2] : null;
        return new IncludeDirective(searchParameter, targetType);
    }

    /// <summary>
    /// A resolved _include directive: the search parameter to follow, plus the optional resource type the
    /// followed references must have.
    /// </summary>
    private sealed record IncludeDirective(SearchParameter SearchParameter, string TargetType);

    // FIXME: Move this ResourceExtensions or some other better place.
    private IEnumerable<string> GetIncludeReferences(Resource resource, IEnumerable<SearchParameter> searchParameters)
    {
        foreach (var searchParameter in searchParameters.Where(parameter => parameter.Resource == resource.TypeName))
        {
            if (string.IsNullOrWhiteSpace(searchParameter.Expression))
                continue;

            IEnumerable<Base> values;
            try
            {
                values = resource.SelectNew(
                    searchParameter.Expression,
                    new FhirEvaluationContext { ElementResolver = _resourceResolver.Resolve });
            }
            catch (Exception)
            {
                continue;
            }

            foreach (var reference in values.OfType<ResourceReference>())
            {
                if (!string.IsNullOrWhiteSpace(reference.Reference))
                    yield return reference.Reference;
            }
        }
    }
}
