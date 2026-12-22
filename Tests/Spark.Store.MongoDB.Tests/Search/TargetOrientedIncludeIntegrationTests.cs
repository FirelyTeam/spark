/*
 * Copyright (c) 2026, Incendi <info@incendi.no>
 *
 * SPDX-License-Identifier: BSD-3-Clause
 */

using Hl7.Fhir.Model;
using Hl7.Fhir.Rest;
using Spark.Engine.Core;
using Spark.Engine.Service;
using System;
using System.Net;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Spark.Store.MongoDB.Tests.Search;

/// <summary>
/// Pins the orientation rule of _include against a real MongoDB store. Per
/// https://hl7.org/fhir/search.html#_include, _include "is used to follow links 'forward'": the
/// directive's [resource] component is "the name of the source resource from which the join comes",
/// so the reference must live in the frontier (matched) resources. A directive that names a
/// parameter pointing *at* the searched type (e.g. _include=Encounter:subject on a Patient search)
/// therefore has no forward join to follow: "If there is no reference, or no matching resource ...
/// then the resource is omitted, and no error is returned." The reverse scenario is spelled
/// _revinclude, which TargetTypeIncludeIntegrationTests covers.
/// </summary>
[Trait("Category", "Integration")]
[Collection("MongoDB integration")]
public class TargetOrientedIncludeIntegrationTests : MongoSearchTestBase
{
    public TargetOrientedIncludeIntegrationTests(MongoDbFixture fixture) : base(fixture)
    {
    }

    /// <summary>
    /// A target-oriented _include (the parameter's source type is not the searched type) includes
    /// nothing and must not error, even though the index knows about the referring resource.
    /// </summary>
    [Fact]
    public async Task SearchAsync_TargetOrientedInclude_IncludesNothingWithoutError()
    {
        IFhirService fhirService = await CreateFhirServiceAsync("target-oriented-include");
        await PutResourceAsync(fhirService, Patient("p1"));
        await PutResourceAsync(fhirService, Encounter("e1", "p1"));

        // Sanity check for the test below: the reverse index lookup does find the referring
        // Encounter, so an empty include below can only be about the include orientation.
        FhirResponse direct = await fhirService.SearchAsync("Encounter", SearchParamsFrom(
            new Tuple<string, string>("subject", "Patient/p1")));
        AssertSearchResult(Assert.IsType<Bundle>(direct.Resource), matches: ["Encounter/e1"], includes: []);

        FhirResponse response = await fhirService.SearchAsync("Patient", SearchParamsFrom(
            new Tuple<string, string>("_include", "Encounter:subject")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Bundle bundle = Assert.IsType<Bundle>(response.Resource);
        AssertSearchResult(bundle, matches: ["Patient/p1"], includes: []);
    }

    /// <summary>
    /// The same directive spelled against the source resource (frontier = the Encounter holding the
    /// Encounter.subject reference) does resolve, so the pair of tests above pins the orientation,
    /// not the parameter or the index.
    /// </summary>
    [Fact]
    public async Task SearchAsync_SourceOrientedInclude_FollowsTheReference()
    {
        IFhirService fhirService = await CreateFhirServiceAsync("source-oriented-include");
        await PutResourceAsync(fhirService, Patient("p1"));
        await PutResourceAsync(fhirService, Encounter("e1", "p1"));

        FhirResponse response = await fhirService.SearchAsync("Encounter", SearchParamsFrom(
            new Tuple<string, string>("_include", "Encounter:subject")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Bundle bundle = Assert.IsType<Bundle>(response.Resource);
        AssertSearchResult(bundle, matches: ["Encounter/e1"], includes: ["Patient/p1"]);
    }

    private static Patient Patient(string id) =>
        new() { Id = id, Gender = AdministrativeGender.Male, Name = [new HumanName { Family = "Smith" }] };

    private static Encounter Encounter(string id, string subject) =>
        new() { Id = id, Subject = new ResourceReference($"Patient/{subject}") };
}
