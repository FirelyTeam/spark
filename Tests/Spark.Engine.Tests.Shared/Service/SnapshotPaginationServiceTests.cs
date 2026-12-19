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

    private static ISnapshotPagination CreateService(Snapshot snapshot, IFhirStore fhirStore, IFhirIndex fhirIndex = null)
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
            resourceResolver);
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
        // Per FHIR R5 3.2.1.7.8.1, the entries of a searchset Bundle are unique, and a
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
            bundle.Entry.Single(entry => entry.Resource?.Id == "exam").Search.Mode);
        Assert.Equal(
            Bundle.SearchEntryMode.Match,
            bundle.Entry.Single(entry => entry.Resource?.Id == "pat1").Search.Mode);
    }

    [Fact]
    public async Task GetPageAsync_RevIncludePullsAlreadyMatchedEntry_AppearsOnceWithMatchMode()
    {
        // Same uniqueness rule for _revinclude: with both _include=Observation:subject and
        // _revinclude=Observation:subject, the reverse include finds "exam" again through the
        // included "pat1". It must appear once, still as a match.
        Snapshot snapshot = Snapshot.Create(
            Bundle.BundleType.Searchset,
            selfLink: new Uri($"{BaseUrl}/Observation?category=vital-signs"),
            keys: ["Observation/exam/_history/1"],
            sortBy: null,
            count: 1,
            includes: ["Observation:subject"],
            reverseIncludes: ["Observation:subject"],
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
            ["Patient/pat1"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Patient/pat1"),
                new Patient { Id = "pat1" }),
            // The reverse index stores bare keys, so the revinclude requests "exam"
            // without a version and gets a second Entry for it back.
            ["Observation/exam"] = Entry.Create(
                Bundle.HTTPVerb.GET,
                Key.ParseOperationPath("Observation/exam"),
                new Observation
                {
                    Id = "exam",
                    Subject = new ResourceReference("Patient/pat1")
                }),
        };
        IFhirStore fhirStore = CreateStoreReturning(entriesByOperationPath);

        var searchResults = new SearchResults { "Observation/exam" };
        var mockFhirIndex = new Mock<IFhirIndex>();
        mockFhirIndex
            .Setup(index => index.GetReverseIncludesAsync(It.IsAny<IList<IKey>>(), It.IsAny<IList<string>>()))
            .ReturnsAsync(searchResults);

        ISnapshotPagination service = CreateService(snapshot, fhirStore, mockFhirIndex.Object);

        Bundle bundle = await service.GetPageAsync();

        Assert.Equal(2, bundle.Entry.Count);
        Assert.Single(bundle.Entry, entry => entry.Resource?.Id == "exam");
        Assert.Equal(
            Bundle.SearchEntryMode.Match,
            bundle.Entry.Single(entry => entry.Resource?.Id == "exam").Search.Mode);
        Assert.Equal(
            Bundle.SearchEntryMode.Include,
            bundle.Entry.Single(entry => entry.Resource?.Id == "pat1").Search.Mode);
    }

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
