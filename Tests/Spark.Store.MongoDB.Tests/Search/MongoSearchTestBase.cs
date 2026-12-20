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
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Spark.Store.MongoDB.Tests.Search;

/// <summary>
/// Shared plumbing for the MongoDB search integration tests: builds a fully wired FHIR service against
/// a per-test database of the Testcontainers MongoDB (the same DI the web app uses), stores resources
/// through <see cref="IFhirService"/> so they are indexed like through the API, mirrors the controller's
/// query-string handling (<see cref="SearchParams.FromUriParamList"/>) and follows the stateful page
/// links the snapshot store emits, and asserts the shape of a returned searchset bundle. Test classes
/// inherit this and add only the scenario-specific seeding and resource builders.
/// Needs Docker (Testcontainers); run locally via a normal `dotnet test`.
/// </summary>
public abstract class MongoSearchTestBase
{
    protected readonly MongoDbFixture _mongo;

    protected MongoSearchTestBase(MongoDbFixture mongo) => _mongo = mongo;

    protected async Task<ServiceProvider> CreateProviderAsync(string databaseName, int? includeIterationDepth = null)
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

    protected async Task<IFhirService> CreateFhirServiceAsync(string databaseName, int? includeIterationDepth = null)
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
    protected static async Task<FhirResponse> GetPageFromLinkAsync(IFhirService fhirService, string link)
    {
        Dictionary<string, string> query = ParseQuery(link);

        return await fhirService.GetPageAsync(
            query[FhirParameter.SnapshotId],
            int.Parse(query[FhirParameter.Offset]));
    }

    /// <summary>Reads the stored snapshot a stateful page link points at.</summary>
    protected static async Task<Snapshot> GetSnapshotFromLinkAsync(ServiceProvider provider, Uri link)
    {
        ISnapshotStore snapshotStore = provider.GetRequiredService<ISnapshotStore>();
        return await snapshotStore.GetSnapshotAsync(ParseQuery(link.ToString())[FhirParameter.SnapshotId]);
    }

    protected static List<Tuple<string, string>> ParseParams(string url)
    {
        return [.. new Uri(url).Query.TrimStart('?')
            .Split('&')
            .Select(pair => pair.Split('=', 2))
            .Select(parts => new Tuple<string, string>(
                Uri.UnescapeDataString(parts[0]),
                Uri.UnescapeDataString(parts[1])))];
    }

    protected static Dictionary<string, string> ParseQuery(string url)
    {
        return new Uri(url).Query.TrimStart('?')
            .Split('&')
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(
                parts => Uri.UnescapeDataString(parts[0]),
                parts => Uri.UnescapeDataString(parts[1]));
    }

    protected static async Task PutResourceAsync(IFhirService fhirService, Resource resource)
    {
        IKey key = Key.Create(resource.TypeName, resource.Id);
        FhirResponse response = await fhirService.PutAsync(key, resource);
        if (response.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.OK))
        {
            throw new InvalidOperationException(
                $"Could not store {resource.TypeName}/{resource.Id}: HTTP {(int)response.StatusCode} {response.Resource}");
        }
    }

    /// <summary>Mirrors the controller, which builds the SearchParams from the raw query string.</summary>
    protected static SearchParams SearchParamsFrom(params Tuple<string, string>[] parameters) =>
        SearchParams.FromUriParamList(parameters);

    protected static string ResourceId(Bundle.EntryComponent entry) => $"{entry.Resource.TypeName}/{entry.Resource.Id}";

    protected static List<string> ResourceIds(Bundle bundle) => [.. bundle.Entry.Select(ResourceId)];

    /// <summary>
    /// Asserts that the bundle holds exactly the given matches and includes, each once, that every entry
    /// carries the right search.mode (https://hl7.org/fhir/search.html#entries), and that Bundle.total
    /// counts the matches only, never the included resources. For a page of a paged search, expectedTotal
    /// is the match count of the whole query, not of the page.
    /// </summary>
    protected static void AssertSearchResult(Bundle bundle, string[] matches, string[] includes, int? expectedTotal = null)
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
