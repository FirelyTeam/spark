/*
 * Copyright (c) 2026, Incendi <info@incendi.no>
 *
 * SPDX-License-Identifier: BSD-3-Clause
 */

using Hl7.Fhir.Model;
using Hl7.Fhir.Rest;
using Microsoft.Extensions.DependencyInjection;
using Spark.Engine.Core;
using Spark.Engine.Service;
using System;
using System.Linq;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Spark.Store.MongoDB.Tests.Search;

/// <summary>
/// End-to-end proof that the third directive component, the target type, works against a real MongoDB
/// store. Per https://hl7.org/fhir/search.html#revinclude, both _include and _revinclude accept
/// "[resource]:[parameter]:[targetType]", where [targetType] is "a specific resource type (for when a
/// search parameter refers to references of multiple types)". The scenarios use multi-target search
/// parameters (Observation.performer, Provenance.target) so the filter has something to filter out,
/// and follow the same pipeline as the controller: the query string is parsed with
/// <see cref="SearchParams.FromUriParamList"/>. Needs Docker (Testcontainers); tagged Integration so
/// the cross-platform unit run skips it, while it still runs locally via a normal `dotnet test`.
/// </summary>
[Trait("Category", "Integration")]
[Collection("MongoDB integration")]
public class TargetTypeIncludeIntegrationTests : MongoSearchTestBase
{
    public TargetTypeIncludeIntegrationTests(MongoDbFixture mongo) : base(mongo) { }

    /// <summary>
    /// The regression this whole gap starts from: the greedy parse regex for _revinclude=Provenance:target:Patient
    /// lets the resource type swallow the middle component — it becomes "Provenance:target" — and the search
    /// parameter lookup then throws "Requested value 'Provenance:target' was not found", failing the whole
    /// search instead of including the Provenance.
    /// </summary>
    [Fact]
    public async Task SearchAsync_RevincludeWithTargetType_IncludesReverseReferencesOfThatTargetType()
    {
        IFhirService fhirService = await CreateFhirServiceAsync("targettype-revinclude");
        await PutResourceAsync(fhirService, Patient("p1"));
        await PutResourceAsync(fhirService, Provenance("prov1", "Patient/p1"));
        await PutResourceAsync(fhirService, Medication("med1"));
        await PutResourceAsync(fhirService, Provenance("prov2", "Medication/med1"));

        FhirResponse response = await fhirService.SearchAsync("Patient", SearchParamsFrom(
            new Tuple<string, string>("_revinclude", "Provenance:target:Patient")));

        Bundle bundle = Assert.IsType<Bundle>(response.Resource);
        AssertSearchResult(bundle, matches: ["Patient/p1"], includes: ["Provenance/prov1"]);
        Assert.DoesNotContain("Provenance/prov2", ResourceIds(bundle));
    }

    /// <summary>
    /// The target type filters the resources the reverse join runs from: an iterating
    /// _revinclude:iterate=Provenance:target:Patient must only match Provenances that target a Patient,
    /// so provE (targeting the matched Encounter) stays out even though the first iterate round
    /// contains that Encounter, brought in by the plain _include=Encounter:subject.
    /// </summary>
    [Fact]
    public async Task SearchAsync_RevincludeIterateWithTargetType_FiltersFrontierToTheTargetType()
    {
        IFhirService fhirService = await CreateFhirServiceAsync("targettype-revinclude-iterate");
        await PutResourceAsync(fhirService, Encounter("e1", subject: "p1"));
        await PutResourceAsync(fhirService, Patient("p1"));
        await PutResourceAsync(fhirService, Provenance("provE", "Encounter/e1"));
        await PutResourceAsync(fhirService, Provenance("provP", "Patient/p1"));

        FhirResponse response = await fhirService.SearchAsync("Encounter", SearchParamsFrom(
            new Tuple<string, string>("_include", "Encounter:subject"),
            new Tuple<string, string>("_revinclude:iterate", "Provenance:target:Patient")));

        Bundle bundle = Assert.IsType<Bundle>(response.Resource);
        AssertSearchResult(bundle, matches: ["Encounter/e1"], includes: ["Patient/p1", "Provenance/provP"]);
        Assert.DoesNotContain("Provenance/provE", ResourceIds(bundle));
    }

    /// <summary>
    /// Reverse-side counterpart of the forward match-nothing case: the target type qualifies which type
    /// of reference the parameter follows, so _revinclude=Provenance:target:Patient searched over
    /// Encounter follows only Patient-typed Provenance.target references — none can point back at the
    /// matched Encounters, and the Provenance that DOES target the Encounter (which a plain
    /// _revinclude=Provenance:target would have pulled in) stays out. Nothing is included.
    /// </summary>
    [Fact]
    public async Task SearchAsync_RevincludeWithTargetTypeNotMatchingTheSearchType_IncludesNothing()
    {
        IFhirService fhirService = await CreateFhirServiceAsync("targettype-revinclude-nomatch");
        await PutResourceAsync(fhirService, Encounter("e1", subject: "p1"));
        await PutResourceAsync(fhirService, Patient("p1"));
        await PutResourceAsync(fhirService, Provenance("provE", "Encounter/e1"));
        await PutResourceAsync(fhirService, Provenance("provP", "Patient/p1"));

        FhirResponse response = await fhirService.SearchAsync("Encounter", SearchParamsFrom(
            new Tuple<string, string>("_revinclude", "Provenance:target:Patient")));

        Bundle bundle = Assert.IsType<Bundle>(response.Resource);
        AssertSearchResult(bundle, matches: ["Encounter/e1"], includes: []);
    }

    /// <summary>
    /// Forward direction: _include=Observation:performer:Practitioner follows only the Practitioner
    /// references of the matched Observation; the Device performer stays out.
    /// </summary>
    [Fact]
    public async Task SearchAsync_IncludeWithTargetType_FollowsOnlyReferencesOfThatTargetType()
    {
        IFhirService fhirService = await CreateFhirServiceAsync("targettype-include");
        await PutResourceAsync(fhirService, Observation("o1", "Practitioner/pr1", "Device/dev1"));
        await PutResourceAsync(fhirService, new Practitioner { Id = "pr1" });
        await PutResourceAsync(fhirService, new Device { Id = "dev1" });

        FhirResponse response = await fhirService.SearchAsync("Observation", SearchParamsFrom(
            new Tuple<string, string>("_include", "Observation:performer:Practitioner")));

        Bundle bundle = Assert.IsType<Bundle>(response.Resource);
        AssertSearchResult(bundle, matches: ["Observation/o1"], includes: ["Practitioner/pr1"]);
        Assert.DoesNotContain("Device/dev1", ResourceIds(bundle));
    }

    /// <summary>
    /// A targetType that matches none of the references simply includes nothing, rather than falling
    /// back to including everything.
    /// </summary>
    [Fact]
    public async Task SearchAsync_IncludeWithTargetTypeMatchingNothing_IncludesNothing()
    {
        IFhirService fhirService = await CreateFhirServiceAsync("targettype-include-nomatch");
        await PutResourceAsync(fhirService, Observation("o1", "Practitioner/pr1", "Device/dev1"));
        await PutResourceAsync(fhirService, new Practitioner { Id = "pr1" });
        await PutResourceAsync(fhirService, new Device { Id = "dev1" });

        FhirResponse response = await fhirService.SearchAsync("Observation", SearchParamsFrom(
            new Tuple<string, string>("_include", "Observation:performer:Medication")));

        Bundle bundle = Assert.IsType<Bundle>(response.Resource);
        AssertSearchResult(bundle, matches: ["Observation/o1"], includes: []);
    }

    /// <summary>
    /// Snapshots store directives as strings and rebuild the page links from them, so the targetType
    /// component has to survive both the snapshot round-trip and the canonical notation on the self
    /// link, or paging a targetType-filtered search would silently change its shape.
    /// </summary>
    [Fact]
    public async Task SearchAsync_DirectivesWithTargetType_PreserveTheComponentInSelfLink()
    {
        ServiceProvider provider = await CreateProviderAsync("targettype-selflink");
        IFhirService fhirService = provider.GetRequiredService<IFhirService>();
        await PutResourceAsync(fhirService, Patient("p1"));
        await PutResourceAsync(fhirService, Provenance("prov1", "Patient/p1"));

        FhirResponse response = await fhirService.SearchAsync("Patient", SearchParamsFrom(
            new Tuple<string, string>("_revinclude", "Provenance:target:Patient"),
            new Tuple<string, string>("_revinclude:iterate", "Provenance:target:Patient")));

        Bundle bundle = Assert.IsType<Bundle>(response.Resource);
        Snapshot snapshot = await GetSnapshotFromLinkAsync(provider, bundle.SelfLink!);

        // Same shape as the controller's SearchParams.FromUriParamList(Request.TupledParameters()).
        SearchParams replayed = SearchParams.FromUriParamList(ParseParams(snapshot.FeedSelfLink!.ToString()));
        Assert.Contains(
            replayed.RevInclude,
            revInclude => revInclude.Item1 == "Provenance:target:Patient" && revInclude.Item2 == IncludeModifier.None);
        Assert.Contains(
            replayed.RevInclude,
            revInclude => revInclude.Item1 == "Provenance:target:Patient" && revInclude.Item2 == IncludeModifier.Iterate);
    }

    private static Patient Patient(string id) =>
        new() { Id = id, Gender = AdministrativeGender.Male, Name = [new HumanName { Family = "Smith" }] };

    private static Encounter Encounter(string id, string subject = null) =>
        new()
        {
            Id = id,
            Subject = subject is null ? null : new ResourceReference($"Patient/{subject}")
        };

    private static Observation Observation(string id, params string[] performers) =>
        new()
        {
            Id = id,
            Status = ObservationStatus.Final,
            Performer = [.. performers.Select(performer => new ResourceReference(performer))]
        };

    private static Provenance Provenance(string id, string target) =>
        new()
        {
            Id = id,
            Recorded = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            Target = [new ResourceReference(target)]
        };

    private static Medication Medication(string id) =>
        new() { Id = id, Code = new CodeableConcept("http://snomed.info/sct", "385248002") };
}
