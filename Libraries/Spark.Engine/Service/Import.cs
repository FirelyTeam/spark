/* 
 * Copyright (c) 2015-2018, Firely <info@fire.ly>
 * Copyright (c) 2018-2025, Incendi <info@incendi.no>
 * 
 * SPDX-License-Identifier: BSD-3-Clause
 */

using Hl7.Fhir.Model;
using Spark.Engine.Auxiliary;
using Spark.Engine.Core;
using Spark.Engine.Extensions;
using Spark.Engine.Interfaces;
using System;
using System.Collections.Generic;
using System.Net;
using System.Xml.Linq;

namespace Spark.Engine.Service;

/// <summary>
/// Import can map id's and references in incoming entries to id's and references that are local to the Spark Server.
/// </summary>
internal class Import
{
    // Temporary id (urn:uuid:, urn:guid: or cid:) of an entry -> key it was stored under.
    private readonly Mapper<string, IKey> _mapper;
    // Normalized fullUrl of a POSTed entry -> key it was stored under.
    private readonly Dictionary<string, IKey> _fullUrlMappings = new();
    // Normalized fullUrl -> version assigned to that entry, to keep version-specific references version-specific.
    private readonly Dictionary<string, string> _assignedVersions = new();
    private readonly List<Entry> _entries;
    private readonly ILocalhost _localhost;
    private readonly IIdentityGenerator _generator;

    public Import(ILocalhost localhost, IIdentityGenerator generator)
    {
        _localhost = localhost;
        _generator = generator;
        _mapper = new Mapper<string, IKey>();
        _entries = new List<Entry>();
    }

    public void Add(Entry interaction)
    {
        if (interaction != null && (interaction.State == EntryState.Undefined || interaction.State == EntryState.External))
        { 
            _entries.Add(interaction);
        }
    }

    public void AddMappings(Mapper<string, IKey> mappings)
    {
        _mapper.Merge(mappings);
    }
    public void Add(IEnumerable<Entry> interactions)
    {
        foreach (Entry interaction in interactions)
        {
            Add(interaction);
        }
    }

    public void Internalize()
    {
        InternalizeKeys();
        InternalizeReferences();
        InternalizeState();
    }

    private void InternalizeState()
    {
        foreach (Entry interaction in _entries)
        {
            interaction.State = EntryState.Internal;
        }
    }

    private void InternalizeKeys()
    {
        foreach (Entry interaction in _entries)
        {
            InternalizeKey(interaction);
            AddMatchedConditionalCreateMapping(interaction);
            AddFullUrlMapping(interaction);
        }
    }

    private void InternalizeReferences()
    {
        // fullUrls of all entries in the bundle, whatever their method, to tell a dangling temporary reference apart.
        var bundleFullUrls = new HashSet<string>();
        foreach (Entry entry in _entries)
        {
            if (entry.FullUrl != null)
                bundleFullUrls.Add(EntryIdentity(entry.FullUrl));
        }

        foreach (Entry entry in _entries)
        {
            // Only entries of a transaction or batch can refer to each other by a temporary id.
            InternalizeReferences(entry.Resource, BundleFullUrl.GetRestfulBase(entry.FullUrl),
                entry.RequestMethod != null ? bundleFullUrls : null);
        }
    }

    private static string EntryIdentity(string fullUrl)
    {
        return BundleFullUrl.Normalize(fullUrl, out _) ?? fullUrl;
    }

    /// <summary>
    /// Throws 409 Conflict for a temporary reference (urn:uuid:, urn:guid: or cid:) that does not point to
    /// an entry in the bundle, since it can only be resolved within the transaction
    /// (https://hl7.org/fhir/R4/references.html#literal).
    /// </summary>
    private void ValidateTemporaryReference(string reference, ISet<string> bundleFullUrls)
    {
        if (bundleFullUrls == null || !UriHelper.IsTemporaryUri(reference))
            return;

        // _mapper may also hold mappings handed in by the caller of Transfer.Internalize.
        if (!bundleFullUrls.Contains(EntryIdentity(reference)) && !_mapper.Exists(reference))
        {
            throw Error.Create(HttpStatusCode.Conflict, "This reference does not point to a resource in the server or the current transaction: {0}", reference);
        }
    }

    /// <summary>
    /// Records the key a POSTed bundle entry, identified by <see cref="Entry.FullUrl"/>, is stored under,
    /// so references to that fullUrl elsewhere in the bundle can be updated. That is the newly assigned key,
    /// or the existing resource when a conditional create matched one.
    /// </summary>
    private void AddFullUrlMapping(Entry entry)
    {
        if (entry.RequestMethod != Bundle.HTTPVerb.POST || entry.Key == null)
            return;

        string fullUrl = BundleFullUrl.Normalize(entry.FullUrl, out _);
        if (fullUrl == null)
            return;

        _fullUrlMappings[fullUrl] = entry.Key.WithoutVersion();
        // A matched conditional create is read, not written, so its new version is not known.
        if (entry.Method == Bundle.HTTPVerb.POST && !string.IsNullOrEmpty(entry.Key.VersionId))
        {
            _assignedVersions[fullUrl] = entry.Key.VersionId;
        }
    }

    /// <summary>
    /// Maps the temporary fullUrl of a conditional create that matched an existing resource to that resource.
    /// </summary>
    private void AddMatchedConditionalCreateMapping(Entry entry)
    {
        if (entry.RequestMethod == Bundle.HTTPVerb.POST && entry.Method == Bundle.HTTPVerb.GET
            && entry.Key != null && entry.FullUrl != null && UriHelper.IsTemporaryUri(entry.FullUrl))
        {
            _mapper.Remap(entry.FullUrl, entry.Key.WithoutVersion());
        }
    }

    private IKey Remap(Resource resource)
    {
        Key newKey = _generator.NextKey(resource).WithoutBase();
        IKey localKey = resource.ExtractKey();
        if (_localhost.GetKeyKind(localKey) == KeyKind.Temporary)
        {
            _mapper.Remap(localKey.ResourceId, newKey.WithoutVersion());
        }
        return newKey;
    }

    private IKey RemapHistoryOnly(IKey key)
    {
        return _generator.NextHistoryKey(key).WithoutBase();
    }

    private void InternalizeKey(Entry entry)
    {
        IKey key = entry.Key;

        switch (_localhost.GetKeyKind(key))
        {
            case KeyKind.Foreign:
                {
                    entry.Key = Remap(entry.Resource);
                    return;
                }
            case KeyKind.Temporary:
                {
                    entry.Key = Remap(entry.Resource);
                    return;
                }
            case KeyKind.Local:
            case KeyKind.Internal:
                {
                    if (entry.Method == Bundle.HTTPVerb.PUT || entry.Method == Bundle.HTTPVerb.PATCH || entry.Method == Bundle.HTTPVerb.DELETE)
                    {
                        entry.Key = RemapHistoryOnly(key);
                    }
                    else if(entry.Method == Bundle.HTTPVerb.POST)
                    {
                        entry.Key = Remap(entry.Resource);
                    }
                    return;

                }
            default:
                {
                    // switch can never get here.
                    throw Error.Internal("Unexpected key for resource: " + entry.Key);
                }
        }
    }

    /// <param name="resource">The resource whose references are internalized.</param>
    /// <param name="entryBase">The service base of the entry's fullUrl when it is a RESTful URL; relative
    /// references are resolved against it, or against the server base when <c>null</c>.</param>
    /// <param name="bundleFullUrls">The fullUrls of the entries in the bundle, or <c>null</c> when the resource
    /// is not part of a transaction or batch.</param>
    private void InternalizeReferences(Resource resource, Uri entryBase, ISet<string> bundleFullUrls)
    {
        Visitor action = (element, _) =>
        {
            if (element == null) return;

            if (element is ResourceReference reference)
            {
                if (reference.Url != null)
                {
                    string value = reference.Url.ToString();
                    ValidateTemporaryReference(value, bundleFullUrls);
                    reference.Url = new Uri(InternalizeBundleReference(value, entryBase), UriKind.RelativeOrAbsolute);
                }
            }
            else if (element is FhirUri uri)
            {
                // A uri (e.g. Coding.system or a canonical url) is not a reference, so it is not resolved against
                // the fullUrls of the bundle (https://hl7.org/fhir/R4/http.html#trules).
                uri.Value = InternalizeReference(uri.Value);
            }
            else if (element is Narrative narrative)
            {
                narrative.Div = FixXhtmlDiv(narrative.Div, entryBase);
            }

        };

        Type[] types = { typeof(ResourceReference), typeof(FhirUri), typeof(Narrative) };
            
        Engine.Auxiliary.ResourceVisitor.VisitByType(resource, action, types);
    }

    private IKey InternalizeReference(IKey localkey)
    {
        KeyKind triage = (_localhost.GetKeyKind(localkey));
        if (triage == KeyKind.Foreign) throw new ArgumentException("Cannot internalize foreign reference");

        if (triage == KeyKind.Temporary)
        {
            return GetReplacement(localkey);
        }
        else if (triage == KeyKind.Local)
        {
            return localkey.WithoutBase();
        }
        else
        {
            return localkey;
        }
    }

    /// <summary>
    /// Returns the key the entry with temporary id <paramref name="temporaryKey"/> was stored under,
    /// or <paramref name="temporaryKey"/> itself when no entry in the bundle has that id.
    /// </summary>
    private IKey GetReplacement(IKey temporaryKey)
    {
        return _mapper.TryGet(temporaryKey.ResourceId) ?? temporaryKey;
    }

    /// <summary>
    /// Resolves a reference against the fullUrls of the entries in this bundle
    /// (https://hl7.org/fhir/R4/bundle.html#references). When it points to an entry that was
    /// assigned a new id, returns the reference to that id.
    /// </summary>
    private bool TryResolveBundleReference(string reference, Uri entryBase, out string resolved)
    {
        resolved = null;

        string absolute = BundleFullUrl.ToAbsolute(reference, entryBase ?? _localhost.DefaultBase);
        string fullUrl = BundleFullUrl.Normalize(absolute, out string versionId);
        if (fullUrl == null)
            return false;

        if (!_fullUrlMappings.TryGetValue(fullUrl, out IKey target))
            return false;

        Key key = target.WithoutBase();
        // Version-specific references stay version-specific. When the new version is not known
        // (a conditional create that matched an existing resource) the reference becomes version-independent.
        if (versionId != null && _assignedVersions.TryGetValue(fullUrl, out string assignedVersion))
        {
            key.VersionId = assignedVersion;
        }

        resolved = key.ToUri().ToString();
        return true;
    }

    /// <summary>
    /// Internalizes a reference or narrative link, first resolving it against the fullUrls of the bundle.
    /// </summary>
    private string InternalizeBundleReference(string reference, Uri entryBase)
    {
        return TryResolveBundleReference(reference, entryBase, out string resolved)
            ? resolved
            : InternalizeReference(reference);
    }

    private string InternalizeReference(string uristring)
    {
        if (string.IsNullOrWhiteSpace(uristring)) return uristring;

        Uri uri = new Uri(uristring, UriKind.RelativeOrAbsolute);

        // If it is a reference to another contained resource do not internalize.
        // BALLOT: this seems very... ad hoc.
        if (uri.HasFragment()) return uristring;

        if (uri.IsTemporaryUri() || _localhost.IsBaseOf(uri))
        {
            IKey key = _localhost.UriToKey(uri);
            return InternalizeReference(key).ToUri().ToString();
        }
        else
        {
            return uristring;
        }
    }

    private string FixXhtmlDiv(string div, Uri entryBase)
    {
        try
        {
            XDocument xdoc = XDocument.Parse(div);
            xdoc.VisitAttributes("img", "src", (n) => n.Value = InternalizeBundleReference(n.Value, entryBase));
            xdoc.VisitAttributes("a", "href", (n) => n.Value = InternalizeBundleReference(n.Value, entryBase));
            return xdoc.ToString();

        }
        catch
        {
            // illegal xml, don't bother, just return the argument
            // todo: should we really allow illegal xml ? /mh
            return div;
        }
    }
}
