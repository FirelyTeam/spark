/*
 * Copyright (c) 2026, Incendi <info@incendi.no>
 *
 * SPDX-License-Identifier: BSD-3-Clause
 */

using Hl7.Fhir.Model;
using Hl7.Fhir.Rest;
using Microsoft.Extensions.DependencyInjection;
using Spark.Engine;
using Spark.Engine.Core;
using Spark.Engine.Extensions;
using Spark.Engine.Search;
using Spark.Engine.Service;
using Spark.Engine.Store.Interfaces;
using Spark.Store.MongoDB.Extensions;
using Spark.Store.MongoDB.Tests;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Spark.Store.MongoDB.Tests.Search;

/// <summary>
/// End-to-end proof that <c>_include:iterate</c> and <c>_revinclude:iterate</c> work against a real
/// MongoDB store: resources are stored through <see cref="IFhirService"/> (which indexes them
/// synchronously), the search request reaches the pipeline exactly as the controller hands over the
/// query string (via <see cref="SearchParams.FromUriParamList"/>), and the returned searchset bundle
/// is asserted to carry the included chain. Needs Docker (Testcontainers); tagged Integration so the
/// cross-platform unit run skips it, while it still runs locally via a normal `dotnet test`.
/// Per https://hl7.org/fhir/search.html#modifieriterate, the ":iterate modifier is used to indicate
/// that an inclusion directive should be applied to included resources as well, rather than only
/// the matching resources".
/// </summary>
[Trait("Category", "Integration")]
[Collection("MongoDB integration")]
public class IterateIncludeIntegrationTests
{
    private readonly MongoDbFixture _mongo;

    public IterateIncludeIntegrationTests(MongoDbFixture mongo) => _mongo = mongo;

    /// <summary>
    /// Two iterating directives chain across three resource types: the Observation match pulls in its
    /// Encounter (_include:iterate=Observation:encounter), and that Encounter pulls in its Patient
    /// (_include:iterate=Encounter:subject).
    /// </summary>
    [Fact]
    public async Task SearchAsync_WithIterateIncludes_ResolvesChainAcrossThreeResourceTypes()
    {
        IFhirService fhirService = await CreateFhirServiceAsync("iterate-chain");
        await SeedObservationEncounterPatientAsync(fhirService);

        FhirResponse response = await fhirService.SearchAsync("Observation", SearchParamsFrom(
            new Tuple<string, string>("_include:iterate", "Observation:encounter"),
            new Tuple<string, string>("_include:iterate", "Encounter:subject")));

        Bundle bundle = Assert.IsType<Bundle>(response.Resource);
        AssertSearchResult(bundle, matches: ["Observation/o1"], includes: ["Encounter/e1", "Patient/p1"]);
    }

    /// <summary>
    /// The iterating directives are stored in the snapshot and replayed for every page, so the second
    /// page of a paged search must iterate from its own match: with _count=1 the Observation on page 2
    /// pulls in its own Encounter and Patient, exactly like the one on page 1. The page is fetched by
    /// following the bundle's next link the way a client would. Which chain lands on which page depends
    /// on the store's unguaranteed natural order (no _sort), so the test asserts that each page holds
    /// exactly one whole chain and the two pages together hold both.
    /// </summary>
    [Fact]
    public async Task SearchAsync_PagedSearch_IterateIncludesReplayOnNextPage()
    {
        IFhirService fhirService = await CreateFhirServiceAsync("iterate-paging");
        await PutResourceAsync(fhirService, Observation("o1", subject: "p1", encounter: "e1"));
        await PutResourceAsync(fhirService, Encounter("e1", subject: "p1"));
        await PutResourceAsync(fhirService, Patient("p1"));
        await PutResourceAsync(fhirService, Observation("o2", subject: "p2", encounter: "e2"));
        await PutResourceAsync(fhirService, Encounter("e2", subject: "p2"));
        await PutResourceAsync(fhirService, Patient("p2"));

        FhirResponse firstPageResponse = await fhirService.SearchAsync("Observation", SearchParamsFrom(
            new Tuple<string, string>("_count", "1"),
            new Tuple<string, string>("_include:iterate", "Observation:encounter"),
            new Tuple<string, string>("_include:iterate", "Encounter:subject")));

        string[][] chains =
        [
            ["Observation/o1", "Encounter/e1", "Patient/p1"],
            ["Observation/o2", "Encounter/e2", "Patient/p2"],
        ];

        Bundle firstPage = Assert.IsType<Bundle>(firstPageResponse.Resource);
        string[] firstPageChain = FindChain(chains, firstPage);
        AssertSearchResult(firstPage, matches: firstPageChain[..1], includes: firstPageChain[1..], expectedTotal: 2);
        Assert.NotNull(firstPage.NextLink);

        FhirResponse secondPageResponse = await GetPageFromLinkAsync(fhirService, firstPage.NextLink!.ToString());
        Bundle secondPage = Assert.IsType<Bundle>(secondPageResponse.Resource);
        string[] secondPageChain = FindChain(chains, secondPage);
        Assert.NotSame(firstPageChain, secondPageChain);
        AssertSearchResult(secondPage, matches: secondPageChain[..1], includes: secondPageChain[1..], expectedTotal: 2);
    }

    /// <summary>
    /// Reverse and forward iterating directives feed each other: the reverse directive brings in the
    /// Observations that point at the matched Patient, and the forward directive then applies to
    /// those Observations - not only to the search matches. The Encounter is only reachable through
    /// the included Observation, never from the Patient itself.
    /// </summary>
    [Fact]
    public async Task SearchAsync_WithIterateRevAndForwardIncludes_ChainsReverseIntoForward()
    {
        IFhirService fhirService = await CreateFhirServiceAsync("iterate-rev-then-fwd");
        await PutResourceAsync(fhirService, Patient("p1"));
        await PutResourceAsync(fhirService, Observation("o1", subject: "p1"));
        await PutResourceAsync(fhirService, Observation("o2", subject: "p1", encounter: "e1"));
        await PutResourceAsync(fhirService, Encounter("e1"));

        FhirResponse response = await fhirService.SearchAsync("Patient", SearchParamsFrom(
            new Tuple<string, string>("_revinclude:iterate", "Observation:subject"),
            new Tuple<string, string>("_include:iterate", "Observation:encounter")));

        Bundle bundle = Assert.IsType<Bundle>(response.Resource);
        AssertSearchResult(bundle,
            matches: ["Patient/p1"],
            includes: ["Observation/o1", "Observation/o2", "Encounter/e1"]);
    }

    /// <summary>
    /// A plain directive feeds an iterating one, the shape of the spec's own example
    /// (MedicationDispense?_include=MedicationDispense:prescription&amp;_include:iterate=MedicationRequest:requester):
    /// the plain _include brings in the Encounter from the matched Observation, and the iterating
    /// directive must then follow that Encounter's subject. Encounter:subject never applies to the
    /// Observation match itself, so the Patient is only reachable through the plain directive's result.
    /// </summary>
    [Fact]
    public async Task SearchAsync_PlainIncludeFeedsIterateInclude()
    {
        IFhirService fhirService = await CreateFhirServiceAsync("iterate-plain-then-iterate");
        await SeedObservationEncounterPatientAsync(fhirService);

        FhirResponse response = await fhirService.SearchAsync("Observation", SearchParamsFrom(
            new Tuple<string, string>("_include", "Observation:encounter"),
            new Tuple<string, string>("_include:iterate", "Encounter:subject")));

        Bundle bundle = Assert.IsType<Bundle>(response.Resource);
        AssertSearchResult(bundle, matches: ["Observation/o1"], includes: ["Encounter/e1", "Patient/p1"]);
    }

    /// <summary>
    /// When a resource is reachable through more than one iterating directive it enters the bundle
    /// exactly once: Encounter e1 arrives in the first round through _revinclude:iterate=
    /// Encounter:subject and again in the second round from Observation o1 through Observation:
    /// encounter.
    /// </summary>
    [Fact]
    public async Task SearchAsync_ResourceReachedByTwoIteratePaths_EntersBundleOnce()
    {
        IFhirService fhirService = await CreateFhirServiceAsync("iterate-dedup");
        await PutResourceAsync(fhirService, Patient("p1"));
        await PutResourceAsync(fhirService, Encounter("e1", subject: "p1"));
        await PutResourceAsync(fhirService, Observation("o1", subject: "p1", encounter: "e1"));

        FhirResponse response = await fhirService.SearchAsync("Patient", SearchParamsFrom(
            new Tuple<string, string>("_revinclude:iterate", "Observation:subject"),
            new Tuple<string, string>("_revinclude:iterate", "Encounter:subject"),
            new Tuple<string, string>("_include:iterate", "Observation:encounter")));

        Bundle bundle = Assert.IsType<Bundle>(response.Resource);
        AssertSearchResult(bundle, matches: ["Patient/p1"], includes: ["Encounter/e1", "Observation/o1"]);
    }

    /// <summary>
    /// Without :iterate a directive applies to the search matches only - one level deep. The same
    /// graph as the first test must therefore yield the Encounter but stop there.
    /// </summary>
    [Fact]
    public async Task SearchAsync_WithoutIterate_AppliesIncludesOneLevelOnly()
    {
        IFhirService fhirService = await CreateFhirServiceAsync("iterate-plain");
        await SeedObservationEncounterPatientAsync(fhirService);

        FhirResponse response = await fhirService.SearchAsync("Observation", SearchParamsFrom(
            new Tuple<string, string>("_include", "Observation:encounter"),
            new Tuple<string, string>("_include", "Encounter:subject")));

        Bundle bundle = Assert.IsType<Bundle>(response.Resource);
        AssertSearchResult(bundle, matches: ["Observation/o1"], includes: ["Encounter/e1"]);
        Assert.DoesNotContain("Patient/p1", ResourceIds(bundle));
    }

    /// <summary>
    /// Servers are expected to limit how far iterating goes. Encounter e2 is only reachable in the
    /// third iterating round (o1 -> e1 -> l1 -> e2), so with SearchSettings.IncludeIterationDepth
    /// set to 2 it must stay out of the bundle - while the default depth of 3 finds it.
    /// </summary>
    [Fact]
    public async Task SearchAsync_IterateDepthCap_StopsChainsBeyondTheCap()
    {
        IFhirService capped = await CreateFhirServiceAsync("iterate-depth-cap", includeIterationDepth: 2);
        await SeedLocationChainAsync(capped);

        FhirResponse response = await capped.SearchAsync("Observation", SearchParamsFrom(
            new Tuple<string, string>("_include:iterate", "Observation:encounter"),
            new Tuple<string, string>("_include:iterate", "Encounter:location"),
            new Tuple<string, string>("_revinclude:iterate", "Encounter:location")));

        Bundle bundle = Assert.IsType<Bundle>(response.Resource);
        AssertSearchResult(bundle, matches: ["Observation/o1"], includes: ["Encounter/e1", "Location/l1"]);
        Assert.DoesNotContain("Encounter/e2", ResourceIds(bundle));
    }

    [Fact]
    public async Task SearchAsync_DefaultIterateDepth_ReachesTheThirdRound()
    {
        IFhirService fhirService = await CreateFhirServiceAsync("iterate-default-depth");
        await SeedLocationChainAsync(fhirService);

        FhirResponse response = await fhirService.SearchAsync("Observation", SearchParamsFrom(
            new Tuple<string, string>("_include:iterate", "Observation:encounter"),
            new Tuple<string, string>("_include:iterate", "Encounter:location"),
            new Tuple<string, string>("_revinclude:iterate", "Encounter:location")));

        Bundle bundle = Assert.IsType<Bundle>(response.Resource);
        AssertSearchResult(bundle,
            matches: ["Observation/o1"],
            includes: ["Encounter/e1", "Location/l1", "Encounter/e2"]);
    }

    /// <summary>
    /// When no snapshot store is configured there is no server-side state to page through, and the page
    /// links replay the whole search by appending _offset to the snapshot's self link. The self link
    /// therefore has to carry the canonical _include:iterate and _revinclude:iterate notation and parse
    /// back into iterating directives. The snapshot store lets the self link be inspected as the
    /// pipeline stored it.
    /// </summary>
    [Fact]
    public async Task SearchAsync_WithIterateIncludes_StoresCanonicalNotationInSelfLink()
    {
        ServiceProvider provider = await CreateProviderAsync("iterate-selflink");
        IFhirService fhirService = provider.GetRequiredService<IFhirService>();
        await SeedObservationEncounterPatientAsync(fhirService);

        FhirResponse response = await fhirService.SearchAsync("Observation", SearchParamsFrom(
            new Tuple<string, string>("_include:iterate", "Observation:encounter"),
            new Tuple<string, string>("_include:iterate", "Encounter:subject"),
            new Tuple<string, string>("_revinclude:iterate", "Encounter:subject")));

        // The search fits on one page, so read the snapshot off the self link: with the Mongo store even
        // page 1's self link is stateful (/_snapshot?id=…&_offset=0).
        Bundle bundle = Assert.IsType<Bundle>(response.Resource);
        Snapshot snapshot = await GetSnapshotFromLinkAsync(provider, bundle.SelfLink!);

        // Same shape as the controller's SearchParams.FromUriParamList(Request.TupledParameters()).
        // Parse as pairs, not a dictionary: the self link repeats _include:iterate once per directive.
        SearchParams replayed = SearchParams.FromUriParamList(ParseParams(snapshot.FeedSelfLink!.ToString()));
        Assert.Contains(
            replayed.Include,
            include => include.Item1 == "Observation:encounter" && include.Item2 == IncludeModifier.Iterate);
        Assert.Contains(
            replayed.Include,
            include => include.Item1 == "Encounter:subject" && include.Item2 == IncludeModifier.Iterate);
        Assert.Contains(
            replayed.RevInclude,
            revInclude => revInclude.Item1 == "Encounter:subject" && revInclude.Item2 == IncludeModifier.Iterate);
    }

    private async Task<ServiceProvider> CreateProviderAsync(string databaseName, int? includeIterationDepth = null)
    {
        SparkSettings sparkSettings = new() { Endpoint = new Uri("http://localhost/fhir") };
        if (includeIterationDepth is int depth)
        {
            sparkSettings.Search = new SearchSettings { IncludeIterationDepth = depth };
        }

        ServiceCollection services = new();
        services.AddLogging();
        services.AddMongoFhirStore(new StoreSettings
        {
            ConnectionString = _mongo.CreateConnectionString(databaseName)
        });
        services.AddFhirWithMvc(sparkSettings);
        ServiceProvider provider = services.BuildServiceProvider();

        // The web app does this through a hosted service; the searcher and indexer use the migration
        // state to pick the index layout, so refresh it before touching the store.
        IDatabaseMigrationService migrationService = provider.GetRequiredService<IDatabaseMigrationService>();
        await migrationService.RefreshAsync(TestContext.Current.CancellationToken);

        return provider;
    }

    private async Task<IFhirService> CreateFhirServiceAsync(string databaseName, int? includeIterationDepth = null)
    {
        ServiceProvider provider = await CreateProviderAsync(databaseName, includeIterationDepth);
        return provider.GetRequiredService<IFhirService>();
    }

    /// <summary>
    /// Follows a page link the way a client does: with the Mongo snapshot store the links are stateful
    /// (/_snapshot?id=…&amp;_offset=…, per FhirParameter.SnapshotId/Offset), so the snapshot id and page
    /// index are read from the link and handed to IFhirService.GetPageAsync, which is what the _snapshot
    /// route calls.
    /// </summary>
    private static async Task<FhirResponse> GetPageFromLinkAsync(IFhirService fhirService, string link)
    {
        Dictionary<string, string> query = ParseQuery(link);

        return await fhirService.GetPageAsync(
            query[FhirParameter.SnapshotId],
            int.Parse(query[FhirParameter.Offset]));
    }

    /// <summary>Reads the stored snapshot a stateful page link points at.</summary>
    private static async Task<Snapshot> GetSnapshotFromLinkAsync(ServiceProvider provider, Uri link)
    {
        ISnapshotStore snapshotStore = provider.GetRequiredService<ISnapshotStore>();
        return await snapshotStore.GetSnapshotAsync(ParseQuery(link.ToString())[FhirParameter.SnapshotId]);
    }

    private static List<Tuple<string, string>> ParseParams(string url)
    {
        return [.. new Uri(url).Query.TrimStart('?')
            .Split('&')
            .Select(pair => pair.Split('=', 2))
            .Select(parts => new Tuple<string, string>(
                Uri.UnescapeDataString(parts[0]),
                Uri.UnescapeDataString(parts[1])))];
    }

    private static Dictionary<string, string> ParseQuery(string url)
    {
        return new Uri(url).Query.TrimStart('?')
            .Split('&')
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(
                parts => Uri.UnescapeDataString(parts[0]),
                parts => Uri.UnescapeDataString(parts[1]));
    }

    private static async Task SeedObservationEncounterPatientAsync(IFhirService fhirService)
    {
        await PutResourceAsync(fhirService, Observation("o1", subject: "p1", encounter: "e1"));
        await PutResourceAsync(fhirService, Encounter("e1", subject: "p1"));
        await PutResourceAsync(fhirService, Patient("p1"));
    }

    /// <summary>
    /// o1 -> e1 -> l1 and e2 -> l1: with iterating includes, e2 is only reached in the round that
    /// processes the location included in the round before it.
    /// </summary>
    private static async Task SeedLocationChainAsync(IFhirService fhirService)
    {
        await PutResourceAsync(fhirService, Observation("o1", encounter: "e1"));
        await PutResourceAsync(fhirService, Encounter("e1", location: "l1"));
        await PutResourceAsync(fhirService, Encounter("e2", location: "l1"));
        await PutResourceAsync(fhirService, new Location { Id = "l1", Name = "Room 1" });
    }

    private static async Task PutResourceAsync(IFhirService fhirService, Resource resource)
    {
        IKey key = Key.Create(resource.TypeName, resource.Id);
        FhirResponse response = await fhirService.PutAsync(key, resource);
        if (response.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.OK))
        {
            throw new InvalidOperationException(
                $"Could not store {resource.TypeName}/{resource.Id}: HTTP {(int)response.StatusCode} {response.Resource}");
        }
    }

    private static Patient Patient(string id) =>
        new() { Id = id, Gender = AdministrativeGender.Male, Name = [new HumanName { Family = "Smith" }] };

    private static Encounter Encounter(string id, string subject = null, string location = null) =>
        new()
        {
            Id = id,
            Subject = subject is null ? null : new ResourceReference($"Patient/{subject}"),
            Location = location is null ? [] : [new Encounter.LocationComponent { Location = new ResourceReference($"Location/{location}") }]
        };

    private static Observation Observation(string id, string subject = null, string encounter = null) =>
        new()
        {
            Id = id,
            Status = ObservationStatus.Final,
            Subject = subject is null ? null : new ResourceReference($"Patient/{subject}"),
            Encounter = encounter is null ? null : new ResourceReference($"Encounter/{encounter}")
        };

    /// <summary>Mirrors the controller, which builds the SearchParams from the raw query string.</summary>
    private static SearchParams SearchParamsFrom(params Tuple<string, string>[] parameters) =>
        SearchParams.FromUriParamList(parameters);

    private static string ResourceId(Bundle.EntryComponent entry) => $"{entry.Resource.TypeName}/{entry.Resource.Id}";

    private static List<string> ResourceIds(Bundle bundle) => [.. bundle.Entry.Select(ResourceId)];

    /// <summary>
    /// Finds the chain a page holds whole: the one whose resource ids match the page exactly. A page
    /// holding a mix of the two chains, or an incomplete chain, matches none of them and fails the test.
    /// </summary>
    private static string[] FindChain(string[][] chains, Bundle page)
    {
        List<string> pageIds = ResourceIds(page).Order(StringComparer.Ordinal).ToList();
        string[] chain = chains.FirstOrDefault(candidate => candidate.Order(StringComparer.Ordinal).SequenceEqual(pageIds));
        if (chain is null)
        {
            Assert.Fail(
                $"Page holds [{string.Join(", ", pageIds)}], which is none of the expected chains: " +
                string.Join(", ", chains.Select(expected => $"[{string.Join(", ", expected)}]")));
        }

        return chain;
    }

    /// <summary>
    /// Asserts that the bundle holds exactly the given matches and includes, each once, that every entry
    /// carries the right search.mode (https://hl7.org/fhir/search.html#entries), and that Bundle.total
    /// counts the matches only, never the included resources. For a page of a paged search, expectedTotal
    /// is the match count of the whole query, not of the page.
    /// </summary>
    private static void AssertSearchResult(Bundle bundle, string[] matches, string[] includes, int? expectedTotal = null)
    {
        Assert.Equal(
            matches.Concat(includes).Order(StringComparer.Ordinal),
            ResourceIds(bundle).Order(StringComparer.Ordinal));
        Assert.Equal(expectedTotal ?? matches.Length, bundle.Total);

        // The ids are unique at this point, so each entry can be looked up by its resource id.
        Dictionary<string, Bundle.SearchEntryMode?> modes = bundle.Entry.ToDictionary(ResourceId, entry => entry.Search?.Mode);
        Assert.All(matches, id => Assert.Equal(Bundle.SearchEntryMode.Match, modes[id]));
        Assert.All(includes, id => Assert.Equal(Bundle.SearchEntryMode.Include, modes[id]));
    }
}
