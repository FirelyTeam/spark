/*
 * Copyright (c) 2026, Incendi <info@incendi.no>
 *
 * SPDX-License-Identifier: BSD-3-Clause
 */

using Hl7.Fhir.FhirPath;
using Hl7.Fhir.Model;
using Hl7.Fhir.Specification;
using Moq;
using Spark.Engine.Core;
using Spark.Engine.Extensions;
using Spark.Engine.Interfaces;
using Spark.Engine.Search;
using Spark.Engine.Service;
using Spark.Engine.Service.FhirServiceExtensions;
using Spark.Engine.Store.Interfaces;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Spark.Engine.Tests.Service;

public class SnapshotPaginationServiceTests
{
    private const string BaseUrl = "http://localhost/fhir";

    private static ISnapshotPagination CreateService(Snapshot snapshot, Entry[] entries = null)
    {
        FhirModel fhirModel = new();
        ElementNavFhirExtensions.PrepareFhirSymbolTableFunctions();
        ResourceResolver resourceResolver = new(
            fhirModel.SupportedResources,
            new PocoStructureDefinitionSummaryProvider());

        var mockFhirIndex = new Mock<IFhirIndex>();
        var mockFhirStore = new Mock<IFhirStore>();
        var mockTransfer = new Mock<ITransfer>();
        var mockLocalhost = new Mock<ILocalhost>();
        var calculator = new SnapshotPaginationCalculator();

        mockLocalhost
            .Setup(l => l.Absolute(It.IsAny<Uri>()))
            .Returns<Uri>(u => u.IsAbsoluteUri ? u : new Uri(new Uri(BaseUrl), u));

        mockFhirStore
            .Setup(store => store.GetAsync(It.IsAny<IEnumerable<IKey>>(), It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync(entries ?? []);

        return new SnapshotPaginationService(
            mockFhirIndex.Object,
            mockFhirStore.Object,
            mockTransfer.Object,
            mockLocalhost.Object,
            calculator,
            snapshot,
            fhirModel,
            resourceResolver);
    }

    private static ISnapshotPagination CreateService(
        Snapshot snapshot,
        IFhirStore fhirStore,
        IFhirIndex fhirIndex = null,
        int includeIterationDepth = SearchSettings.DefaultIncludeIterationDepth)
    {
        var mockTransfer = new Mock<ITransfer>();
        var mockLocalhost = new Mock<ILocalhost>();
        var calculator = new SnapshotPaginationCalculator();

        mockLocalhost
            .Setup(l => l.Absolute(It.IsAny<Uri>()))
            .Returns<Uri>(u => u.IsAbsoluteUri ? u : new Uri(new Uri(BaseUrl), u));

        FhirModel fhirModel = new();
        ElementNavFhirExtensions.PrepareFhirSymbolTableFunctions();
        ResourceResolver resourceResolver = new(
            fhirModel.SupportedResources,
            new PocoStructureDefinitionSummaryProvider());

        return new SnapshotPaginationService(
            fhirIndex ?? new Mock<IFhirIndex>().Object,
            fhirStore,
            mockTransfer.Object,
            mockLocalhost.Object,
            calculator,
            snapshot,
            fhirModel,
            resourceResolver,
            includeIterationDepth);
    }

    [Fact]
    public async Task GetPageAsync_WhenIsCountOnly_ReturnsBundleWithTotalSet()
    {
        const int expectedCount = 42;
        var snapshot = Snapshot.CreateCountOnly(Bundle.BundleType.Searchset, new Uri($"{BaseUrl}/Patient"), count: 42);
        var service = CreateService(snapshot);

        var bundle = await service.GetPageAsync();

        Assert.Equal(expectedCount, bundle.Total);
    }

    [Fact]
    public async Task GetPageAsync_WhenIsCountOnly_ReturnsEmptyEntries()
    {
        var snapshot = Snapshot.CreateCountOnly(Bundle.BundleType.Searchset, new Uri($"{BaseUrl}/Patient"), count: 42);
        var service = CreateService(snapshot);

        var bundle = await service.GetPageAsync();

        Assert.Empty(bundle.Entry);
    }

    [Fact]
    public async Task GetPageAsync_WhenIsCountOnly_HasNoNavigationLinks()
    {
        var snapshot = Snapshot.CreateCountOnly(Bundle.BundleType.Searchset, new Uri($"{BaseUrl}/Patient"), count: 42);
        var service = CreateService(snapshot);

        var bundle = await service.GetPageAsync();

        Assert.Null(bundle.FirstLink);
        Assert.Null(bundle.LastLink);
        Assert.Null(bundle.NextLink);
        Assert.Null(bundle.PreviousLink);
    }

    [Fact]
    public async Task GetPageAsync_WhenIsCountOnly_HasSelfLink()
    {
        var snapshot = Snapshot.CreateCountOnly(Bundle.BundleType.Searchset, new Uri($"{BaseUrl}/Patient"), count: 42);
        var service = CreateService(snapshot);

        var bundle = await service.GetPageAsync();

        Assert.NotNull(bundle.SelfLink);
    }

    [Fact]
    public async Task GetPageAsync_WhenIsCountOnly_BundleTypeIsSearchset()
    {
        var snapshot = Snapshot.CreateCountOnly(Bundle.BundleType.Searchset, new Uri($"{BaseUrl}/Patient"), count: 42);
        var service = CreateService(snapshot);

        var bundle = await service.GetPageAsync();

        Assert.Equal(Bundle.BundleType.Searchset, bundle.Type);
    }

    [Fact]
    public async Task GetPageAsync_EntriesComesBackInTheSameOrderKeysWereStoredInTheSnapshot()
    {
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Patient"),
            keys:
            [
                "Patient/1/_history/1",
                "Patient/2/_history/1",
                "Patient/3/_history/1",
            ],
            sortBy: null,
            count: 10,
            includes: [],
            reverseIncludes: [],
            elements: []
        );
        Entry[] entries =
        [
            Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/3/_history/1"),
                new Patient { Id = "3" }
            ),
            Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/2/_history/1"),
                new Patient { Id = "2" }
            ),
            Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/1/_history/1"),
                new Patient { Id = "1" }
            ),
        ];
        ISnapshotPagination snapshotPagination = CreateService(snapshot, entries);

        Bundle bundle = await snapshotPagination.GetPageAsync();

        Assert.Equal(["1", "2", "3"], bundle.Entry.Select(entry => entry.Resource?.Id));
    }

    [Fact]
    public async Task GetPageAsync_WithSnapshotElements_ShouldPassElementsToFhirStore()
    {
        string[] expectedElements = ["id", "name"];
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Patient"),
            keys: ["Patient/1/_history/1"],
            sortBy: null,
            count: 10,
            includes: [],
            reverseIncludes: [],
            elements: expectedElements
        );
        var mockFhirStore = new Mock<IFhirStore>();
        mockFhirStore
            .Setup(store => store.GetAsync(It.IsAny<IEnumerable<IKey>>(), It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync(
            [
                Entry.Create(
                    Bundle.HTTPVerb.GET,
                    Key.ParseOperationPath("Patient/1/_history/1"),
                    new Patient { Id = "1" }
                )
            ]);
        var service = CreateService(snapshot, mockFhirStore.Object);

        await service.GetPageAsync();

        mockFhirStore.Verify(
            store => store.GetAsync(
                It.IsAny<IEnumerable<IKey>>(),
                It.Is<IEnumerable<string>>(elements => elements.SequenceEqual(expectedElements))),
            Times.Once);
    }

    [Fact]
    public async Task GetPageAsync_WithForwardInclude_MarksEntriesWithMatchAndIncludeSearchMode()
    {
        // Per https://hl7.org/fhir/search.html#revinclude, entries brought in by _include must be marked with
        // search.mode "include", while the actual matches are marked "match".
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Observation?category=vital-signs"),
            keys: ["Observation/exam/_history/1"],
            sortBy: null,
            count: 1,
            includes: ["Observation:subject"],
            reverseIncludes: [],
            elements: []);

        var observation = new Observation
        {
            Id = "exam",
            Subject = new ResourceReference("Patient/pat1")
        };
        var patient = new Patient { Id = "pat1" };

        var entriesByOperationPath = new Dictionary<string, Entry>
        {
            ["Observation/exam/_history/1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Observation/exam/_history/1"),
                observation),
            ["Patient/pat1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/pat1"),
                patient),
        };
        IFhirStore fhirStore = CreateStoreReturning(entriesByOperationPath);

        ISnapshotPagination service = CreateService(snapshot, fhirStore);

        Bundle bundle = await service.GetPageAsync();

        Assert.Equal(2, bundle.Entry.Count);
        // Included entries must not inflate Bundle.total.
        Assert.Equal(1, bundle.Total);

        Bundle.EntryComponent matchEntry = bundle.Entry.Single(entry => entry.Resource is Observation);
        Bundle.EntryComponent includeEntry = bundle.Entry.Single(entry => entry.Resource is Patient);

        Assert.NotNull(matchEntry.Search);
        Assert.Equal(Bundle.SearchEntryMode.Match, matchEntry.Search.Mode);

        Assert.NotNull(includeEntry.Search);
        Assert.Equal(Bundle.SearchEntryMode.Include, includeEntry.Search.Mode);
    }

    [Fact]
    public async Task GetPageAsync_WithReverseInclude_MarksEntriesWithMatchAndIncludeSearchMode()
    {
        // Same requirement for entries brought in by _revinclude.
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Patient?_id=pat1"),
            keys: ["Patient/pat1/_history/1"],
            sortBy: null,
            count: 1,
            includes: [],
            reverseIncludes: ["Observation:subject"],
            elements: []);

        var patient = new Patient { Id = "pat1" };

        var entriesByOperationPath = new Dictionary<string, Entry>
        {
            ["Patient/pat1/_history/1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/pat1/_history/1"),
                patient),
            ["Observation/obs1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Observation/obs1"),
                new Observation
                {
                    Id = "obs1",
                    Subject = new ResourceReference("Patient/pat1")
                }),
            ["Observation/obs2"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Observation/obs2"),
                new Observation
                {
                    Id = "obs2",
                    Subject = new ResourceReference("Patient/pat1")
                }),
        };
        IFhirStore fhirStore = CreateStoreReturning(entriesByOperationPath);

        var searchResults = new SearchResults { "Observation/obs1", "Observation/obs2" };
        var mockFhirIndex = new Mock<IFhirIndex>();
        mockFhirIndex
            .Setup(index => index.GetReverseIncludesAsync(It.IsAny<IList<IKey>>(), It.IsAny<IList<string>>()))
            .ReturnsAsync(searchResults);

        ISnapshotPagination service = CreateService(snapshot, fhirStore, mockFhirIndex.Object);

        Bundle bundle = await service.GetPageAsync();

        Assert.Equal(3, bundle.Entry.Count);
        // RevIncluded entries must not inflate Bundle.total.
        Assert.Equal(1, bundle.Total);

        Bundle.EntryComponent matchEntry = bundle.Entry.Single(entry => entry.Resource is Patient);
        Bundle.EntryComponent[] includeEntries = bundle.Entry.Where(entry => entry.Resource is Observation).ToArray();

        Assert.Equal(2, includeEntries.Length);
        Assert.NotNull(matchEntry.Search);
        Assert.Equal(Bundle.SearchEntryMode.Match, matchEntry.Search.Mode);

        foreach (Bundle.EntryComponent includeEntry in includeEntries)
        {
            Assert.NotNull(includeEntry.Search);
            Assert.Equal(Bundle.SearchEntryMode.Include, includeEntry.Search.Mode);
        }
    }

    [Fact]
    public async Task GetPageAsync_EntryThatIsBothMatchAndInclude_AppearsOnceWithMatchMode()
    {
        // Per https://hl7.org/fhir/search.html#revinclude, the entries of a searchset Bundle are unique, and a
        // resource that is both a search match and brought in by an include must appear
        // once, as a match. (Observation:subject is used because it exists in all five versions.)
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Observation?category=vital-signs"),
            keys: ["Observation/exam/_history/1", "Patient/pat1/_history/1"],
            sortBy: null,
            count: 2,
            includes: ["Observation:subject"],
            reverseIncludes: [],
            elements: []);

        var entriesByOperationPath = new Dictionary<string, Entry>
        {
            ["Observation/exam/_history/1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Observation/exam/_history/1"),
                new Observation
                {
                    Id = "exam",
                    Subject = new ResourceReference("Patient/pat1")
                }),
            ["Patient/pat1/_history/1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/pat1/_history/1"),
                new Patient { Id = "pat1" }),
            // The include resolves the reference without a version, so it requests
            // a bare key and gets a second Entry for the same resource back.
            ["Patient/pat1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/pat1"),
                new Patient { Id = "pat1" }),
        };
        IFhirStore fhirStore = CreateStoreReturning(entriesByOperationPath);

        ISnapshotPagination service = CreateService(snapshot, fhirStore);

        Bundle bundle = await service.GetPageAsync();

        Assert.Equal(2, bundle.Entry.Count);
        Assert.Single(bundle.Entry, entry => entry.Resource?.Id == "pat1");
        Assert.Equal(
            Bundle.SearchEntryMode.Match,
            bundle.Entry.Single(entry => entry.Resource?.Id == "exam").Search?.Mode);
        Assert.Equal(
            Bundle.SearchEntryMode.Match,
            bundle.Entry.Single(entry => entry.Resource?.Id == "pat1").Search?.Mode);
    }

    [Fact]
    public async Task GetPageAsync_RevIncludePullsAlreadyMatchedEntry_AppearsOnceWithMatchMode()
    {
        // Same uniqueness rule for _revinclude: "pat2" is found by the search itself, and
        // _revinclude=Patient:link also finds it because its link references the matched "pat1".
        // It must appear once, still as a match. (Patient.link exists in all five versions.)
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Patient?family=x"),
            keys: ["Patient/pat1/_history/1", "Patient/pat2/_history/1"],
            sortBy: null,
            count: 2,
            includes: [],
            reverseIncludes: ["Patient:link"],
            elements: []);

        var entriesByOperationPath = new Dictionary<string, Entry>
        {
            ["Patient/pat1/_history/1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/pat1/_history/1"),
                new Patient { Id = "pat1" }),
            ["Patient/pat2/_history/1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/pat2/_history/1"),
                LinkedPatient("pat2", "pat1")),
            // The reverse index stores bare keys, so the revinclude would request "pat2"
            // without a version and get a second Entry for it back.
            ["Patient/pat2"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/pat2"),
                LinkedPatient("pat2", "pat1")),
        };
        IFhirStore fhirStore = CreateStoreReturning(entriesByOperationPath);

        var mockFhirIndex = new Mock<IFhirIndex>();
        mockFhirIndex
            .Setup(index => index.GetReverseIncludesAsync(It.IsAny<IList<IKey>>(), It.IsAny<IList<string>>()))
            .Returns<IList<IKey>, IList<string>>((keys, directives) =>
            {
                var result = new SearchResults();
                // pat2 links to pat1, so querying "Patient:link" against pat1 returns pat2.
                if (directives.Any(directive => directive == "Patient:link")
                    && keys.Any(key => key.TypeName == "Patient" && key.ResourceId == "pat1"))
                {
                    result.Add("Patient/pat2");
                }
                return Task.FromResult(result);
            });

        ISnapshotPagination service = CreateService(snapshot, fhirStore, mockFhirIndex.Object);

        Bundle bundle = await service.GetPageAsync();

        Assert.Equal(2, bundle.Entry.Count);
        Assert.Single(bundle.Entry, entry => entry.Resource?.Id == "pat2");
        Assert.Equal(
            Bundle.SearchEntryMode.Match,
            bundle.Entry.Single(entry => entry.Resource?.Id == "pat1").Search?.Mode);
        Assert.Equal(
            Bundle.SearchEntryMode.Match,
            bundle.Entry.Single(entry => entry.Resource?.Id == "pat2").Search?.Mode);
        Assert.Equal(2, bundle.Total);
    }

    [Fact]
    public async Task GetPageAsync_IterateInclude_TraversesReferenceChain()
    {
        // Per https://hl7.org/fhir/search.html#revinclude, _include:iterate repeats the include for the resources
        // found in the previous pass, so a chain of references is followed transitively.
        // "iterate:Patient:link" is the snapshot's internal encoding of _include:iterate=Patient:link.
        // Patient:link is used because it is self-referencing and exists in all five versions.
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Patient?name=c"),
            keys: ["Patient/c/_history/1"],
            sortBy: null,
            count: 1,
            includes: ["iterate:Patient:link"],
            reverseIncludes: [],
            elements: []);

        // Chain: c -> b -> a via Patient.link.other
        var entriesByOperationPath = new Dictionary<string, Entry>
        {
            ["Patient/c/_history/1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/c/_history/1"),
                LinkedPatient("c", "b")),
            ["Patient/b"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/b"),
                LinkedPatient("b", "a")),
            ["Patient/a"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/a"),
                LinkedPatient("a", null)),
        };
        IFhirStore fhirStore = CreateStoreReturning(entriesByOperationPath);

        ISnapshotPagination service = CreateService(snapshot, fhirStore);

        Bundle bundle = await service.GetPageAsync();

        Assert.Equal(
            ["c", "b", "a"],
            bundle.Entry.Select(entry => entry.Resource?.Id));
        Assert.Equal(Bundle.SearchEntryMode.Match, bundle.Entry[0].Search?.Mode);
        Assert.Equal(Bundle.SearchEntryMode.Include, bundle.Entry[1].Search?.Mode);
        Assert.Equal(Bundle.SearchEntryMode.Include, bundle.Entry[2].Search?.Mode);
        Assert.Equal(1, bundle.Total);
    }

    [Fact]
    public async Task GetPageAsync_OnSecondPage_IterateInclude_AppliesToThatPageMatches()
    {
        // The iterating directives are stored in the snapshot and replayed for every page, so fetching a
        // later page must iterate from that page's matches, not only from the first page's.
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Patient?name=c"),
            keys: ["Patient/c/_history/1", "Patient/b"],
            sortBy: null,
            count: 1,
            includes: ["iterate:Patient:link"],
            reverseIncludes: [],
            elements: []);

        // Chain: c -> b -> a via Patient.link.other. Page 2's match is "b", and "a" is only
        // reachable by iterating the include from "b".
        var entriesByOperationPath = new Dictionary<string, Entry>
        {
            ["Patient/c/_history/1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/c/_history/1"),
                LinkedPatient("c", "b")),
            ["Patient/b"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/b"),
                LinkedPatient("b", "a")),
            ["Patient/a"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/a"),
                LinkedPatient("a", null)),
        };
        IFhirStore fhirStore = CreateStoreReturning(entriesByOperationPath);

        ISnapshotPagination service = CreateService(snapshot, fhirStore);

        Bundle bundle = await service.GetPageAsync(1);

        Assert.Equal(
            ["b", "a"],
            bundle.Entry.Select(entry => entry.Resource?.Id));
        Assert.Equal(Bundle.SearchEntryMode.Match, bundle.Entry[0].Search?.Mode);
        Assert.Equal(Bundle.SearchEntryMode.Include, bundle.Entry[1].Search?.Mode);
        Assert.Equal(2, bundle.Total);
    }

    [Fact]
    public async Task GetPageAsync_WhenSnapshotHasNoId_BuildsPageLinksByReplayingTheQuery()
    {
        // Without a snapshot store there is no server-side state to point at, so page links replay the
        // whole search: each link is the snapshot's self link - the original query, iterating include
        // directives included - plus an _offset parameter.
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Patient?name=c&_include:iterate=Patient:link"),
            keys: ["Patient/c/_history/1", "Patient/b"],
            sortBy: null,
            count: 1,
            includes: ["iterate:Patient:link"],
            reverseIncludes: [],
            elements: []);
        // Snapshot.Create gives the snapshot an id even without a store; PagingService clears it when
        // no snapshot store is configured, which is what switches the links to replaying the query.
        snapshot.Id = null;

        ISnapshotPagination service = CreateService(snapshot);

        Bundle bundle = await service.GetPageAsync();

        Assert.Equal($"{BaseUrl}/Patient?name=c&_include:iterate=Patient:link", bundle.SelfLink?.ToString());

        Dictionary<string, string> nextLinkQuery = ParseQuery(bundle.NextLink?.ToString());
        Assert.StartsWith($"{BaseUrl}/Patient?", bundle.NextLink?.ToString());
        Assert.Equal("1", nextLinkQuery["_offset"]);
        // The directive the client replays the search with must still carry its :iterate modifier.
        Assert.Equal("Patient:link", nextLinkQuery["_include:iterate"]);
    }

    [Fact]
    public async Task GetPageAsync_ReverseInclude_AppliesToMatchEntriesOnly()
    {
        // Per https://hl7.org/fhir/search.html#revinclude, _revinclude is applied to the search matches, not to the
        // resources brought in by _include. Only the matched "c" may be used to look up
        // reverse references; "d" (which links to c) must be found, "c" itself must not be
        // looked up through the included "b".
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Patient?name=c"),
            keys: ["Patient/c/_history/1"],
            sortBy: null,
            count: 1,
            includes: ["Patient:link"],
            reverseIncludes: ["Patient:link"],
            elements: []);

        // c -> b via link; d -> c in the other direction (revinclude hit)
        var entriesByOperationPath = new Dictionary<string, Entry>
        {
            ["Patient/c/_history/1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/c/_history/1"),
                LinkedPatient("c", "b")),
            ["Patient/b"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/b"),
                LinkedPatient("b", null)),
            ["Patient/d"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/d"),
                LinkedPatient("d", "c")),
        };
        IFhirStore fhirStore = CreateStoreReturning(entriesByOperationPath);

        var requestedKeys = new List<string>();
        var mockFhirIndex = new Mock<IFhirIndex>();
        mockFhirIndex
            .Setup(index => index.GetReverseIncludesAsync(It.IsAny<IList<IKey>>(), It.IsAny<IList<string>>()))
            .Returns<IList<IKey>, IList<string>>((keys, _) =>
            {
                lock (requestedKeys)
                {
                    requestedKeys.AddRange(keys.Select(key => key.ToOperationPath()));
                }
                var result = new SearchResults();
                foreach (IKey key in keys)
                {
                    if (key.ResourceId == "c")
                    {
                        result.Add("Patient/d");
                    }
                }
                return Task.FromResult(result);
            });

        ISnapshotPagination service = CreateService(snapshot, fhirStore, mockFhirIndex.Object);

        Bundle bundle = await service.GetPageAsync();

        // The reverse include must only be asked about the match ("c"), not about the
        // _include result ("b").
        Assert.All(requestedKeys, key => Assert.Contains("c", key));
        Assert.DoesNotContain(requestedKeys, key => key.Contains("/b"));

        Assert.Equal(
            ["c", "b", "d"],
            bundle.Entry.Select(entry => entry.Resource?.Id));
        Assert.Equal(Bundle.SearchEntryMode.Match, bundle.Entry[0].Search?.Mode);
        Assert.Equal(Bundle.SearchEntryMode.Include, bundle.Entry[1].Search?.Mode);
        Assert.Equal(Bundle.SearchEntryMode.Include, bundle.Entry[2].Search?.Mode);
        Assert.Equal(1, bundle.Total);
    }

    [Fact]
    public async Task GetPageAsync_IterateReverseInclude_TraversesReverseChain()
    {
        // _revinclude + _revinclude:iterate repeats the reverse include for the resources
        // found in the previous pass. The mock only answers for the normalized directive
        // string "Patient:link", the way MongoSearcher ignores unknown parameter names.
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Patient?name=a"),
            keys: ["Patient/a/_history/1"],
            sortBy: null,
            count: 1,
            includes: [],
            reverseIncludes: ["Patient:link", "iterate:Patient:link"],
            elements: []);

        // Forward links: b -> a, c -> b. Reverse from a: b, then c.
        var entriesByOperationPath = new Dictionary<string, Entry>
        {
            ["Patient/a/_history/1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/a/_history/1"),
                LinkedPatient("a", null)),
            ["Patient/b"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/b"),
                LinkedPatient("b", "a")),
            ["Patient/c"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/c"),
                LinkedPatient("c", "b")),
        };
        IFhirStore fhirStore = CreateStoreReturning(entriesByOperationPath);

        var reverseChildren = new Dictionary<string, string> { ["a"] = "b", ["b"] = "c" };
        var mockFhirIndex = new Mock<IFhirIndex>();
        mockFhirIndex
            .Setup(index => index.GetReverseIncludesAsync(It.IsAny<IList<IKey>>(), It.IsAny<IList<string>>()))
            .Returns<IList<IKey>, IList<string>>((keys, directives) =>
            {
                var result = new SearchResults();
                if (directives.Any(directive => directive == "Patient:link"))
                {
                    foreach (IKey key in keys)
                    {
                        if (reverseChildren.TryGetValue(key.ResourceId, out string child))
                        {
                            result.Add($"Patient/{child}");
                        }
                    }
                }
                return Task.FromResult(result);
            });

        ISnapshotPagination service = CreateService(snapshot, fhirStore, mockFhirIndex.Object);

        Bundle bundle = await service.GetPageAsync();

        Assert.Equal(
            ["a", "b", "c"],
            bundle.Entry.Select(entry => entry.Resource?.Id));
        Assert.Equal(Bundle.SearchEntryMode.Match, bundle.Entry[0].Search?.Mode);
        Assert.Equal(Bundle.SearchEntryMode.Include, bundle.Entry[1].Search?.Mode);
        Assert.Equal(Bundle.SearchEntryMode.Include, bundle.Entry[2].Search?.Mode);
        Assert.Equal(1, bundle.Total);
    }

    [Fact]
    public async Task GetPageAsync_IterateInclude_WithCyclicReferences_Terminates()
    {
        // Per https://hl7.org/fhir/search.html#revinclude, _include:iterate must terminate even when references
        // form a cycle. The store returns fresh Entry instances for every read, the way a
        // real store deserializes resources, so identity must be Type/id, not object reference.
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Patient?name=x"),
            keys: ["Patient/x/_history/1"],
            sortBy: null,
            count: 1,
            includes: ["iterate:Patient:link"],
            reverseIncludes: [],
            elements: []);

        var links = new Dictionary<string, string> { ["x"] = "y", ["y"] = "x" };
        var mockFhirStore = new Mock<IFhirStore>();
        mockFhirStore
            .Setup(store => store.GetAsync(It.IsAny<IEnumerable<IKey>>(), It.IsAny<IEnumerable<string>>()))
            .Returns<IEnumerable<IKey>, IEnumerable<string>>(
                (keys, _) => Task.FromResult<IList<Entry>>(
                    keys.Select(key => Entry.Create(
                        Bundle.HTTPVerb.GET,
                        key,
                        LinkedPatient(key.ResourceId, links.GetValueOrDefault(key.ResourceId)))).ToList()));

        ISnapshotPagination service = CreateService(snapshot, mockFhirStore.Object);

        System.Threading.Tasks.Task<Bundle> pageTask = Task.Run(() => service.GetPageAsync());
        Task winner = await Task.WhenAny(pageTask, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.True(
            ReferenceEquals(winner, pageTask),
            "GetPageAsync did not terminate within 10 seconds: _include:iterate looped over a reference cycle.");
        Bundle bundle = await pageTask;

        Assert.Equal(
            ["x", "y"],
            bundle.Entry.Select(entry => entry.Resource?.Id));
        Assert.Equal(Bundle.SearchEntryMode.Match, bundle.Entry[0].Search?.Mode);
        Assert.Equal(Bundle.SearchEntryMode.Include, bundle.Entry[1].Search?.Mode);
    }

    [Fact]
    public async Task GetPageAsync_SuffixIterateModifier_IsNotTreatedAsIterate()
    {
        // The canonical R5 notation for the iterate modifier is the prefix form
        // (_include:iterate=Type:parameter). A third component in Type:parameter:third is the targetType
        // position ("[_include|_revinclude]=[resource]:[parameter]:[targetType]",
        // https://hl7.org/fhir/search.html#revinclude), not a modifier - so it must not switch the
        // directive to iterating. Here "iterate" names no resource type, so no reference is followed
        // and the chain stops at the match.
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Patient?name=c"),
            keys: ["Patient/c/_history/1"],
            sortBy: null,
            count: 1,
            includes: ["Patient:link:iterate"],
            reverseIncludes: [],
            elements: []);

        var entriesByOperationPath = new Dictionary<string, Entry>
        {
            ["Patient/c/_history/1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/c/_history/1"),
                LinkedPatient("c", "b")),
            ["Patient/b"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/b"),
                LinkedPatient("b", "a")),
            ["Patient/a"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/a"),
                LinkedPatient("a", null)),
        };
        IFhirStore fhirStore = CreateStoreReturning(entriesByOperationPath);

        ISnapshotPagination service = CreateService(snapshot, fhirStore);

        Bundle bundle = await service.GetPageAsync();

        Assert.Equal(
            ["c"],
            bundle.Entry.Select(entry => entry.Resource?.Id));
    }

    [Fact]
    public async Task GetPageAsync_IterateInclude_StopsAtDefaultIterationDepth()
    {
        // Per https://hl7.org/fhir/search.html#revinclude, servers "are expected to limit the
        // number of iterations done to an appropriate level". The chain is longer than the
        // default cap, so the last patient must not be included.
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Patient?name=e"),
            keys: ["Patient/e/_history/1"],
            sortBy: null,
            count: 1,
            includes: ["iterate:Patient:link"],
            reverseIncludes: [],
            elements: []);

        // Chain: e -> d -> c -> b -> a via Patient.link.other
        var entriesByOperationPath = new Dictionary<string, Entry>
        {
            ["Patient/e/_history/1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/e/_history/1"),
                LinkedPatient("e", "d")),
            ["Patient/d"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/d"),
                LinkedPatient("d", "c")),
            ["Patient/c"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/c"),
                LinkedPatient("c", "b")),
            ["Patient/b"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/b"),
                LinkedPatient("b", "a")),
            ["Patient/a"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/a"),
                LinkedPatient("a", null)),
        };
        IFhirStore fhirStore = CreateStoreReturning(entriesByOperationPath);

        ISnapshotPagination service = CreateService(snapshot, fhirStore);

        Bundle bundle = await service.GetPageAsync();

        // Default cap of 3 iterations: e plus d, c, b; "a" is only reachable at iteration 4.
        Assert.Equal(
            ["e", "d", "c", "b"],
            bundle.Entry.Select(entry => entry.Resource?.Id));
        Assert.Equal(1, bundle.Total);
    }

    [Fact]
    public async Task GetPageAsync_IterateReverseInclude_StopsAtDefaultIterationDepth()
    {
        // Same server-side limit for _revinclude:iterate chains.
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Patient?name=a"),
            keys: ["Patient/a/_history/1"],
            sortBy: null,
            count: 1,
            includes: [],
            reverseIncludes: ["iterate:Patient:link"],
            elements: []);

        var entriesByOperationPath = new Dictionary<string, Entry>
        {
            ["Patient/a/_history/1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/a/_history/1"),
                LinkedPatient("a", null)),
            ["Patient/b"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/b"),
                LinkedPatient("b", "a")),
            ["Patient/c"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/c"),
                LinkedPatient("c", "b")),
            ["Patient/d"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/d"),
                LinkedPatient("d", "c")),
            ["Patient/e"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/e"),
                LinkedPatient("e", "d")),
        };
        IFhirStore fhirStore = CreateStoreReturning(entriesByOperationPath);

        // Forward links: b -> a -> ..., so in reverse from a: b, then c, d, e.
        var reverseChildren = new Dictionary<string, string> { ["a"] = "b", ["b"] = "c", ["c"] = "d", ["d"] = "e" };
        var mockFhirIndex = new Mock<IFhirIndex>();
        mockFhirIndex
            .Setup(index => index.GetReverseIncludesAsync(It.IsAny<IList<IKey>>(), It.IsAny<IList<string>>()))
            .Returns<IList<IKey>, IList<string>>((keys, directives) =>
            {
                var result = new SearchResults();
                if (directives.Any(directive => directive == "Patient:link"))
                {
                    foreach (IKey key in keys)
                    {
                        if (reverseChildren.TryGetValue(key.ResourceId, out string child))
                        {
                            result.Add($"Patient/{child}");
                        }
                    }
                }
                return Task.FromResult(result);
            });

        ISnapshotPagination service = CreateService(snapshot, fhirStore, mockFhirIndex.Object);

        Bundle bundle = await service.GetPageAsync();

        // Default cap of 3 iterations: a plus b, c, d; "e" is only reachable at iteration 4.
        Assert.Equal(
            ["a", "b", "c", "d"],
            bundle.Entry.Select(entry => entry.Resource?.Id));
        Assert.Equal(1, bundle.Total);
    }

    [Fact]
    public async Task GetPageAsync_IterateInclude_HonorsConfiguredIterationDepth()
    {
        // The cap is a configured maximum, not a constant: at depth 1, _include:iterate
        // behaves like a single-level include. SearchSettings.IncludeIterationDepth is the
        // configuration surface; it is passed to the service as an int.
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Patient?name=e"),
            keys: ["Patient/e/_history/1"],
            sortBy: null,
            count: 1,
            includes: ["iterate:Patient:link"],
            reverseIncludes: [],
            elements: []);

        var entriesByOperationPath = new Dictionary<string, Entry>
        {
            ["Patient/e/_history/1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/e/_history/1"),
                LinkedPatient("e", "d")),
            ["Patient/d"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/d"),
                LinkedPatient("d", "c")),
            ["Patient/c"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/c"),
                LinkedPatient("c", null)),
        };
        IFhirStore fhirStore = CreateStoreReturning(entriesByOperationPath);

        ISnapshotPagination service = CreateService(snapshot, fhirStore, includeIterationDepth: 1);

        Bundle bundle = await service.GetPageAsync();

        Assert.Equal(
            ["e", "d"],
            bundle.Entry.Select(entry => entry.Resource?.Id));
    }

    [Fact]
    public async Task GetPageAsync_IterateInclude_AppliesToResourcesFromOtherInclude()
    {
        // Per https://hl7.org/fhir/search.html#revinclude, _include:iterate applies to the resources found by
        // the preceding _include/_revinclude parameters, not only to the resources its own directive found.
        // The spec's own example is covered by GetPageAsync_IterateInclude_SpecExampleMedicationDispense below;
        // this test adds the same cross-directive shape using parameters registered identically in every
        // supported version: the plain Encounter:subject brings in the Patient, and iterate Patient:link
        // must follow that Patient's link.
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Encounter?date=2026"),
            keys: ["Encounter/e1/_history/1"],
            sortBy: null,
            count: 1,
            includes: ["Encounter:subject", "iterate:Patient:link"],
            reverseIncludes: [],
            elements: []);

        var entriesByOperationPath = new Dictionary<string, Entry>
        {
            ["Encounter/e1/_history/1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Encounter/e1/_history/1"),
                new Encounter
                {
                    Id = "e1",
                    Subject = new ResourceReference("Patient/p1")
                }),
            ["Patient/p1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/p1"),
                LinkedPatient("p1", "p2")),
            ["Patient/p2"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/p2"),
                LinkedPatient("p2", null)),
        };
        IFhirStore fhirStore = CreateStoreReturning(entriesByOperationPath);

        ISnapshotPagination service = CreateService(snapshot, fhirStore);

        Bundle bundle = await service.GetPageAsync();

        Assert.Equal(
            ["e1", "p1", "p2"],
            bundle.Entry.Select(entry => entry.Resource?.Id));
        Assert.Equal(Bundle.SearchEntryMode.Match, bundle.Entry[0].Search?.Mode);
        Assert.Equal(Bundle.SearchEntryMode.Include, bundle.Entry[1].Search?.Mode);
        Assert.Equal(Bundle.SearchEntryMode.Include, bundle.Entry[2].Search?.Mode);
        Assert.Equal(1, bundle.Total);
    }

    [Fact]
    public async Task GetPageAsync_IterateInclude_SpecExampleMedicationDispense()
    {
        // The literal example from https://hl7.org/fhir/search.html#revinclude:
        //   GET [base]/MedicationDispense?_include=MedicationDispense:prescription
        //     &_include:iterate=MedicationRequest:requester
        // The iterate directive must follow requester references on the MedicationRequests brought in by
        // the plain include. Both parameters are registered in all supported versions (prescription resolves
        // to MedicationDispense.authorizingPrescription).
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/MedicationDispense?status=completed"),
            keys: ["MedicationDispense/md1/_history/1"],
            sortBy: null,
            count: 1,
            includes: ["MedicationDispense:prescription", "iterate:MedicationRequest:requester"],
            reverseIncludes: [],
            elements: []);

        var entriesByOperationPath = new Dictionary<string, Entry>
        {
            ["MedicationDispense/md1/_history/1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("MedicationDispense/md1/_history/1"),
                new MedicationDispense
                {
                    Id = "md1",
                    AuthorizingPrescription = [new ResourceReference("MedicationRequest/mr1")]
                }),
            ["MedicationRequest/mr1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("MedicationRequest/mr1"),
                new MedicationRequest
                {
                    Id = "mr1",
                    // In STU3, MedicationRequest.requester is a backbone element (requester.agent);
                    // from R4 on it is a plain reference.
#if STU3_TESTS
                    Requester = new MedicationRequest.RequesterComponent
                    {
                        Agent = new ResourceReference("Practitioner/pr1")
                    }
#else
                    Requester = new ResourceReference("Practitioner/pr1")
#endif
                }),
            ["Practitioner/pr1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Practitioner/pr1"),
                new Practitioner { Id = "pr1" }),
        };
        IFhirStore fhirStore = CreateStoreReturning(entriesByOperationPath);

        ISnapshotPagination service = CreateService(snapshot, fhirStore);

        Bundle bundle = await service.GetPageAsync();

        Assert.Equal(
            ["md1", "mr1", "pr1"],
            bundle.Entry.Select(entry => entry.Resource?.Id));
        Assert.Equal(Bundle.SearchEntryMode.Match, bundle.Entry[0].Search?.Mode);
        Assert.Equal(Bundle.SearchEntryMode.Include, bundle.Entry[1].Search?.Mode);
        Assert.Equal(Bundle.SearchEntryMode.Include, bundle.Entry[2].Search?.Mode);
        Assert.Equal(1, bundle.Total);
    }

    [Fact]
    public async Task GetPageAsync_IterateInclude_AppliesToResourcesFromRevInclude()
    {
        // Per https://hl7.org/fhir/search.html#revinclude, the iterate round runs against everything added by
        // the previous round, forward or reverse: the plain _revinclude brings in the Encounter, and the
        // iterating _include must follow that Encounter's location reference from there.
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Patient?name=p1"),
            keys: ["Patient/p1/_history/1"],
            sortBy: null,
            count: 1,
            includes: ["iterate:Encounter:location"],
            reverseIncludes: ["Encounter:subject"],
            elements: []);

        var entriesByOperationPath = new Dictionary<string, Entry>
        {
            ["Patient/p1/_history/1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/p1/_history/1"),
                new Patient { Id = "p1" }),
            ["Encounter/e1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Encounter/e1"),
                new Encounter
                {
                    Id = "e1",
                    Subject = new ResourceReference("Patient/p1"),
                    Location =
                    [
                        new Encounter.LocationComponent
                        {
                            Location = new ResourceReference("Location/l1")
                        }
                    ]
                }),
            ["Location/l1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Location/l1"),
                new Location { Id = "l1" }),
        };
        IFhirStore fhirStore = CreateStoreReturning(entriesByOperationPath);

        var mockFhirIndex = new Mock<IFhirIndex>();
        mockFhirIndex
            .Setup(index => index.GetReverseIncludesAsync(It.IsAny<IList<IKey>>(), It.IsAny<IList<string>>()))
            .Returns<IList<IKey>, IList<string>>((keys, directives) =>
            {
                var result = new SearchResults();
                if (directives.Any(directive => directive == "Encounter:subject"))
                {
                    foreach (IKey key in keys)
                    {
                        if (key.TypeName == "Patient" && key.ResourceId == "p1")
                        {
                            result.Add("Encounter/e1");
                        }
                    }
                }
                return Task.FromResult(result);
            });

        ISnapshotPagination service = CreateService(snapshot, fhirStore, mockFhirIndex.Object);

        Bundle bundle = await service.GetPageAsync();

        Assert.Equal(
            ["p1", "e1", "l1"],
            bundle.Entry.Select(entry => entry.Resource?.Id));
        Assert.Equal(Bundle.SearchEntryMode.Match, bundle.Entry[0].Search?.Mode);
        Assert.Equal(Bundle.SearchEntryMode.Include, bundle.Entry[1].Search?.Mode);
        Assert.Equal(Bundle.SearchEntryMode.Include, bundle.Entry[2].Search?.Mode);
        Assert.Equal(1, bundle.Total);
    }

    [Fact]
    public async Task GetPageAsync_IterateReverseInclude_AppliesToResourcesFromInclude()
    {
        // The reverse direction of the same rule: the plain _include brings in the Patient from the matched
        // Observation, and the iterating _revinclude must find the Encounter referencing that Patient.
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Observation?category=vital-signs"),
            keys: ["Observation/o1/_history/1"],
            sortBy: null,
            count: 1,
            includes: ["Observation:subject"],
            reverseIncludes: ["iterate:Encounter:subject"],
            elements: []);

        var entriesByOperationPath = new Dictionary<string, Entry>
        {
            ["Observation/o1/_history/1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Observation/o1/_history/1"),
                new Observation { Id = "o1", Subject = new ResourceReference("Patient/p1") }),
            ["Patient/p1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/p1"),
                new Patient { Id = "p1" }),
            ["Encounter/e1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Encounter/e1"),
                new Encounter { Id = "e1", Subject = new ResourceReference("Patient/p1") }),
        };
        IFhirStore fhirStore = CreateStoreReturning(entriesByOperationPath);

        var mockFhirIndex = new Mock<IFhirIndex>();
        mockFhirIndex
            .Setup(index => index.GetReverseIncludesAsync(It.IsAny<IList<IKey>>(), It.IsAny<IList<string>>()))
            .Returns<IList<IKey>, IList<string>>((keys, directives) =>
            {
                var result = new SearchResults();
                if (directives.Any(directive => directive == "Encounter:subject"))
                {
                    foreach (IKey key in keys)
                    {
                        if (key.TypeName == "Patient" && key.ResourceId == "p1")
                        {
                            result.Add("Encounter/e1");
                        }
                    }
                }
                return Task.FromResult(result);
            });

        ISnapshotPagination service = CreateService(snapshot, fhirStore, mockFhirIndex.Object);

        Bundle bundle = await service.GetPageAsync();

        Assert.Equal(
            ["o1", "p1", "e1"],
            bundle.Entry.Select(entry => entry.Resource?.Id));
        Assert.Equal(Bundle.SearchEntryMode.Match, bundle.Entry[0].Search?.Mode);
        Assert.Equal(Bundle.SearchEntryMode.Include, bundle.Entry[1].Search?.Mode);
        Assert.Equal(Bundle.SearchEntryMode.Include, bundle.Entry[2].Search?.Mode);
        Assert.Equal(1, bundle.Total);
    }

    /// <summary>
    /// A directive may carry a third component: "[_include|_revinclude]=[resource]:[parameter]:[targetType]",
    /// where [targetType] is "a specific resource type (for when a search parameter refers to references
    /// of multiple types)" (https://hl7.org/fhir/search.html#revinclude). _include=Observation:performer:Practitioner
    /// must therefore follow only the Practitioner references of the matched resources and leave the Device
    /// references alone. Observation.performer is used because it exists in all five versions and is one of
    /// those multi-target search parameters.
    /// </summary>
    [Fact]
    public async Task GetPageAsync_IncludeWithTargetType_FollowsOnlyReferencesOfThatTargetType()
    {
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Observation?category=vital-signs"),
            keys: ["Observation/o1/_history/1"],
            sortBy: null,
            count: 1,
            includes: ["Observation:performer:Practitioner"],
            reverseIncludes: [],
            elements: []);

        var entriesByOperationPath = new Dictionary<string, Entry>
        {
            ["Observation/o1/_history/1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Observation/o1/_history/1"),
                new Observation
                {
                    Id = "o1",
                    Performer =
                    [
                        new ResourceReference("Practitioner/pr1"),
                        new ResourceReference("Device/dev1"),
                    ]
                }),
            ["Practitioner/pr1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Practitioner/pr1"),
                new Practitioner { Id = "pr1" }),
            // Without the :Practitioner filter this Device reference would be followed too, so the
            // assertion that the bundle holds exactly two entries also pins the filter.
            ["Device/dev1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Device/dev1"),
                new Device { Id = "dev1" }),
        };
        IFhirStore fhirStore = CreateStoreReturning(entriesByOperationPath);

        ISnapshotPagination service = CreateService(snapshot, fhirStore);

        Bundle bundle = await service.GetPageAsync();

        Assert.Equal(
            ["Observation/o1", "Practitioner/pr1"],
            bundle.Entry.Select(entry => $"{entry.Resource!.TypeName}/{entry.Resource.Id}").Order(StringComparer.Ordinal));
        Assert.DoesNotContain("Device/dev1", bundle.Entry.Select(entry => $"{entry.Resource!.TypeName}/{entry.Resource.Id}"));
        Assert.Equal(
            Bundle.SearchEntryMode.Include,
            bundle.Entry.Single(entry => entry.Resource!.Id == "pr1").Search?.Mode);
        Assert.Equal(1, bundle.Total);
    }

    /// <summary>
    /// The target type applies to iterating directives as well: _include:iterate=
    /// Observation:performer:Practitioner iterates performer references but only the ones that point at
    /// a Practitioner. Without the targetType component the Device performer would be brought into the
    /// bundle as well. Observation.performer is multi-target in all five versions.
    /// </summary>
    [Fact]
    public async Task GetPageAsync_IterateIncludeWithTargetType_FiltersTheIteratedReferences()
    {
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Observation?category=vital-signs"),
            keys: ["Observation/o1/_history/1"],
            sortBy: null,
            count: 1,
            includes: ["iterate:Observation:performer:Practitioner"],
            reverseIncludes: [],
            elements: []);

        var entriesByOperationPath = new Dictionary<string, Entry>
        {
            ["Observation/o1/_history/1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Observation/o1/_history/1"),
                new Observation
                {
                    Id = "o1",
                    Performer =
                    [
                        new ResourceReference("Practitioner/pr1"),
                        new ResourceReference("Device/dev1"),
                    ]
                }),
            ["Practitioner/pr1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Practitioner/pr1"),
                new Practitioner { Id = "pr1" }),
            ["Device/dev1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Device/dev1"),
                new Device { Id = "dev1" }),
        };
        IFhirStore fhirStore = CreateStoreReturning(entriesByOperationPath);

        ISnapshotPagination service = CreateService(snapshot, fhirStore);

        Bundle bundle = await service.GetPageAsync();

        Assert.Equal(
            ["Observation/o1", "Practitioner/pr1"],
            bundle.Entry.Select(entry => $"{entry.Resource!.TypeName}/{entry.Resource.Id}").Order(StringComparer.Ordinal));
        Assert.DoesNotContain("Device/dev1", bundle.Entry.Select(entry => $"{entry.Resource!.TypeName}/{entry.Resource.Id}"));
        Assert.Equal(1, bundle.Total);
    }

    private static Dictionary<string, string> ParseQuery(string url)
    {
        var query = new Uri(url).Query.TrimStart('?');
        return query
            .Split('&')
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(
                parts => Uri.UnescapeDataString(parts[0]),
                parts => Uri.UnescapeDataString(parts[1]));
    }

    private static Patient LinkedPatient(string id, string linkTo) =>
        new()
        {
            Id = id,
            Link = linkTo == null
                ? []
                : [new Patient.LinkComponent { Other = new ResourceReference($"Patient/{linkTo}") }]
        };

    private static IFhirStore CreateStoreReturning(IReadOnlyDictionary<string, Entry> entriesByOperationPath)
    {
        var mockFhirStore = new Mock<IFhirStore>();
        mockFhirStore
            .Setup(store => store.GetAsync(It.IsAny<IEnumerable<IKey>>(), It.IsAny<IEnumerable<string>>()))
            .Returns<IEnumerable<IKey>, IEnumerable<string>>(
                (keys, _) => Task.FromResult<IList<Entry>>(
                    keys
                        .Select(key => entriesByOperationPath.GetValueOrDefault(key.ToOperationPath()))
                        .Where(entry => entry != null)
                        .ToList()));
        return mockFhirStore.Object;
    }
}
