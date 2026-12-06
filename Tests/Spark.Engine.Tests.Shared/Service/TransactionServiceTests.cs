/*
 * Copyright (c) 2026, Incendi <info@incendi.no>
 *
 * SPDX-License-Identifier: BSD-3-Clause
 */

using Hl7.Fhir.Model;
using Hl7.Fhir.Rest;
using Moq;
using Spark.Engine.Core;
using Spark.Engine.Interfaces;
using Spark.Engine.Service;
using Spark.Engine.Service.FhirServiceExtensions;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Spark.Engine.Tests.Service;

/// <summary>
/// Tests for https://github.com/FirelyTeam/spark/issues/296.
/// When a transaction Bundle contains a POST entry, the server assigns it a new id and
/// SHALL update any references to that resource in the same bundle
/// (https://hl7.org/fhir/R4/http.html#trules). References are resolved against
/// Bundle.entry.fullUrl (https://hl7.org/fhir/R4/bundle.html#references).
/// </summary>
public class TransactionServiceTests
{
    private static readonly Uri Base = new("http://localhost/fhir");
    private const string ForeignBase = "http://other.example.org/fhir";

    private readonly Mock<ISearchService> _searchService = new();
    private readonly TransactionService _transactionService;
    private readonly Transfer _transfer;
    private readonly IInteractionHandler _interactionHandler = new EchoInteractionHandler();

    public TransactionServiceTests()
    {
        var localhost = new Localhost(Base);
        _transfer = new Transfer(new SequentialIdentityGenerator(), localhost);
        _transactionService = new TransactionService(localhost, _transfer, _searchService.Object);
    }

    [Fact]
    public async Task Transaction_PostWithoutFullUrl_ReferenceToResourceIdIsLeftUntouched()
    {
        // Reproduction from the issue: the Patient has id "foo" but no fullUrl. Without a fullUrl the entry
        // cannot be the target of a reference, so "Patient/foo" refers to a resource on the server.
        var bundle = Transaction(
            Post(null, new Patient
            {
                Id = "foo",
                Name = { new HumanName { Family = "Emerald", Given = new[] { "Caro" } } },
            }),
            Post(null, NewProvenance("Patient/foo")));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        var patient = Single<Patient>(result);
        var provenance = Single<Provenance>(result);

        Assert.NotEqual("foo", patient.Id);
        AssertReferencesResource(provenance.Target.Single(), "Patient", "foo");
    }

    [Fact]
    public async Task Transaction_PostWithLocalFullUrl_RelativeReferenceIsUpdatedToAssignedId()
    {
        // The issue's reproduction, with a fullUrl on the Patient.
        var bundle = Transaction(
            Post($"{Base}/Patient/foo", new Patient { Id = "foo" }),
            Post(null, NewProvenance("Patient/foo")));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        var patient = Single<Patient>(result);
        var provenance = Single<Provenance>(result);

        Assert.NotEqual("foo", patient.Id);
        AssertReferencesResource(provenance.Target.Single(), "Patient", patient.Id);
    }

    [Fact]
    public async Task Transaction_XdsExampleShape_RelativeReferenceIsUpdatedToAssignedId()
    {
        // Shape of the HL7 XDS example (https://hl7.org/fhir/R4/xds-example.html):
        // a urn:uuid DocumentReference refers to a Patient with a RESTful fullUrl as "Patient/a2".
        var bundle = Transaction(
            Post("urn:uuid:3fdc72f4-a11d-4a9d-9260-a9f745779e1d", new DocumentReference
            {
                Subject = new ResourceReference("Patient/a2"),
            }),
            Post($"{Base}/Patient/a2", new Patient { Id = "a2" }));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        var patient = Single<Patient>(result);
        var documentReference = Single<DocumentReference>(result);

        Assert.NotEqual("a2", patient.Id);
        AssertReferencesResource(documentReference.Subject, "Patient", patient.Id);
    }

    [Fact]
    public async Task Transaction_PostWithTemporaryFullUrl_ReferenceIsUpdatedToAssignedId()
    {
        const string patientFullUrl = "urn:uuid:9a3c6f0e-5b1d-4c2a-8e7f-1d2b3c4d5e6f";
        var bundle = Transaction(
            Post(patientFullUrl, new Patient()),
            Post(null, NewProvenance(patientFullUrl)));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        AssertReferencesResource(Single<Provenance>(result).Target.Single(), "Patient", Single<Patient>(result).Id);
    }

    [Theory]
    [InlineData("urn:guid:9a3c6f0e-5b1d-4c2a-8e7f-1d2b3c4d5e6f")]
    [InlineData("cid:patient-1@example.org")]
    public async Task Transaction_PostWithOtherTemporaryFullUrl_ReferenceIsUpdatedToAssignedId(string patientFullUrl)
    {
        var bundle = Transaction(
            Post(patientFullUrl, new Patient()),
            Post(null, NewProvenance(patientFullUrl)));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        AssertReferencesResource(Single<Provenance>(result).Target.Single(), "Patient", Single<Patient>(result).Id);
    }

    [Fact]
    public async Task Transaction_UriEqualToTemporaryFullUrl_IsUpdatedToAssignedId()
    {
        // Documents current behaviour: a temporary uri value pointing to an entry is updated, like a reference.
        const string patientFullUrl = "urn:uuid:9a3c6f0e-5b1d-4c2a-8e7f-1d2b3c4d5e6f";
        var observation = NewObservation(patientFullUrl);
        observation.Extension.Add(new Extension("http://example.org/patient-uri", new FhirUri(patientFullUrl)));
        var bundle = Transaction(
            Post(patientFullUrl, new Patient()),
            Post(null, observation));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        var value = (FhirUri)Single<Observation>(result).Extension.Single().Value;
        Assert.EndsWith($"Patient/{Single<Patient>(result).Id}", value.Value);
    }

    [Fact]
    public async Task Transaction_PostWithOidFullUrl_ReferenceIsUpdatedToAssignedId()
    {
        const string patientFullUrl = "urn:oid:1.2.3.4.5";
        var bundle = Transaction(
            Post(patientFullUrl, new Patient()),
            Post(null, NewProvenance(patientFullUrl)));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        AssertReferencesResource(Single<Provenance>(result).Target.Single(), "Patient", Single<Patient>(result).Id);
    }

    [Fact]
    public async Task Transaction_AbsoluteReferenceEqualToLocalFullUrl_IsUpdatedToAssignedId()
    {
        var bundle = Transaction(
            Post($"{Base}/Patient/foo", new Patient { Id = "foo" }),
            Post(null, NewProvenance($"{Base}/Patient/foo")));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        AssertReferencesResource(Single<Provenance>(result).Target.Single(), "Patient", Single<Patient>(result).Id);
    }

    [Fact]
    public async Task Transaction_VersionSpecificReference_StaysVersionSpecific()
    {
        var bundle = Transaction(
            Post($"{Base}/Patient/foo", new Patient { Id = "foo" }),
            Post(null, NewProvenance("Patient/foo/_history/3")));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        var patient = Single<Patient>(result);
        Assert.EndsWith($"Patient/{patient.Id}/_history/{patient.Meta.VersionId}", Single<Provenance>(result).Target.Single().Reference);
    }

    [Fact]
    public async Task Transaction_VersionSpecificReferenceToResourcePutWithAbsoluteUrl_IsLeftUntouched()
    {
        // A PUT is not a POSTed entry, so a reference to it is not resolved against the fullUrls of the bundle.
        var put = new Bundle.EntryComponent
        {
            Resource = new Patient { Id = "foo" },
            Request = new Bundle.RequestComponent { Method = Bundle.HTTPVerb.PUT, Url = $"{Base}/Patient/foo" },
        };
        var bundle = Transaction(put, Post(null, NewProvenance("Patient/foo/_history/2")));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        Assert.Equal("Patient/foo/_history/2", Single<Provenance>(result).Target.Single().Reference);
    }

    [Fact]
    public async Task Transaction_NarrativeLinkToEntry_IsUpdatedToAssignedId()
    {
        var provenance = NewProvenance("Patient/foo");
        provenance.Text = new Narrative
        {
            Status = Narrative.NarrativeStatus.Generated,
            Div = "<div xmlns=\"http://www.w3.org/1999/xhtml\"><a href=\"Patient/foo\">Caro Emerald</a></div>",
        };
        var bundle = Transaction(
            Post($"{Base}/Patient/foo", new Patient { Id = "foo" }),
            Post(null, provenance));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        var div = Single<Provenance>(result).Text.Div;
        Assert.Contains($"Patient/{Single<Patient>(result).Id}\"", div);
        Assert.DoesNotContain("Patient/foo", div);
    }

    [Fact]
    public async Task Transaction_RelativeReferenceInEntryWithForeignFullUrl_IsResolvedAgainstThatBase()
    {
        var bundle = Transaction(
            Post($"{ForeignBase}/Patient/p1", new Patient { Id = "p1" }),
            Post($"{ForeignBase}/Observation/o1", NewObservation("Patient/p1")));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        AssertReferencesResource(Single<Observation>(result).Subject, "Patient", Single<Patient>(result).Id);
    }

    [Fact]
    public async Task Transaction_RelativeReferenceInEntryWithTemporaryFullUrl_IsNotResolvedAgainstForeignFullUrl()
    {
        // A relative reference in an entry without a RESTful fullUrl resolves against the server base,
        // so it does not match an entry whose fullUrl is on another server.
        var bundle = Transaction(
            Post($"{ForeignBase}/Patient/p1", new Patient { Id = "p1" }),
            Post("urn:uuid:0b6a6c3e-1f43-4e2f-9f43-1b2d6f0a8c11", NewObservation("Patient/p1")));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        AssertReferencesResource(Single<Observation>(result).Subject, "Patient", "p1");
    }

    [Fact]
    public async Task Transaction_ReferenceToResourceOutsideBundle_IsLeftUntouched()
    {
        var bundle = Transaction(
            Post($"{Base}/Patient/foo", new Patient { Id = "foo" }),
            Post(null, NewProvenance("Patient/bar")));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        AssertReferencesResource(Single<Provenance>(result).Target.Single(), "Patient", "bar");
    }

    [Fact]
    public async Task Transaction_AbsoluteReferenceWithQuery_IsNotResolvedToEntry()
    {
        // A reference with a query does not identify a bundle entry, even when its path equals an entry's fullUrl.
        var bundle = Transaction(
            Post($"{Base}/Patient/foo", new Patient { Id = "foo" }),
            Post(null, NewProvenance($"{Base}/Patient/foo?_format=json")));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        Assert.DoesNotContain(Single<Patient>(result).Id, Single<Provenance>(result).Target.Single().Reference);
    }

    [Fact]
    public async Task Transaction_PostWithFullUrlWithFragment_IsNotRegisteredAsEntry()
    {
        // A fullUrl with a fragment points inside a resource, so references to its path are not remapped.
        var bundle = Transaction(
            Post($"{Base}/Patient/foo#p1", new Patient { Id = "foo" }),
            Post(null, NewProvenance("Patient/foo")));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        AssertReferencesResource(Single<Provenance>(result).Target.Single(), "Patient", "foo");
    }

    [Theory]
    [InlineData("urn:uuid:9a3c6f0e-5b1d-4c2a-8e7f-1d2b3c4d5e6f", "urn:uuid:9a3c6f0e-5b1d-4c2a-8e7f-1d2b3c4d5e6f")]
    [InlineData("http://localhost/fhir/Patient/foo", "http://localhost/fhir/Patient/foo")]
    [InlineData("http://localhost/fhir/Patient/foo", "HTTP://LOCALHOST/fhir/Patient/foo/")]
    public async Task Transaction_EntriesWithSameFullUrl_AreRejected(string fullUrl, string sameFullUrl)
    {
        // bdl-7: fullUrl must be unique in a bundle, or else entries with the same fullUrl must have different meta.versionId.
        var bundle = Transaction(
            Post(fullUrl, new Patient()),
            Post(sameFullUrl, new Patient()));

        var exception = await Assert.ThrowsAsync<SparkException>(() => _transactionService.HandleTransactionAsync(bundle, _interactionHandler));

        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
    }

    [Fact]
    public async Task Transaction_EntriesWithSameFullUrlAndDifferentVersions_AreAccepted()
    {
        const string fullUrl = "http://localhost/fhir/Patient/foo";
        var bundle = Transaction(
            Post(fullUrl, new Patient { Meta = new Meta { VersionId = "1" } }),
            Post(fullUrl, new Patient { Meta = new Meta { VersionId = "2" } }));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        Assert.Equal(2, result.Count);
    }

    [Fact]
    public async Task Transaction_OidUriNotInBundle_IsLeftUntouched()
    {
        const string system = "urn:oid:2.16.840.1.113883.6.1";
        var observation = NewObservation("Patient/foo");
        observation.Code = new CodeableConcept(system, "1234-5");
        var bundle = Transaction(
            Post($"{Base}/Patient/foo", new Patient { Id = "foo" }),
            Post(null, observation));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        Assert.Equal(system, Single<Observation>(result).Code.Coding.Single().System);
    }

    [Fact]
    public async Task Transaction_UriEqualToOidFullUrl_IsLeftUntouched()
    {
        // Only references are updated (https://hl7.org/fhir/R4/http.html#trules); a uri such as Coding.system is not a reference.
        const string oid = "urn:oid:2.16.840.1.113883.6.1";
        var observation = NewObservation("Patient/foo");
        observation.Code = new CodeableConcept(oid, "1234-5");
        var bundle = Transaction(
            Post(oid, NewCodeSystem(oid)),
            Post(null, observation));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        Assert.Equal(oid, Single<Observation>(result).Code.Coding.Single().System);
    }

    [Fact]
    public async Task Transaction_CanonicalUrlEqualToOwnFullUrl_IsNotUpdatedToAssignedId()
    {
        // A resource's canonical url often equals its fullUrl; it is not a reference and keeps its identity.
        var codeSystem = NewCodeSystem($"{Base}/CodeSystem/cs1");
        codeSystem.Id = "cs1";
        var bundle = Transaction(Post($"{Base}/CodeSystem/cs1", codeSystem));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        // Local uris may come back relative; compare on the trailing "Type/id" segment.
        Assert.EndsWith("CodeSystem/cs1", Single<CodeSystem>(result).Url);
    }

    [Theory]
    [InlineData("http://exa mple.org/fhir/Patient/foo")]
    [InlineData("Patient/foo")]
    [InlineData("/fhir/Patient/foo")]
    public async Task Transaction_EntryWithMalformedFullUrl_IsRejected(string fullUrl)
    {
        // Bundle.entry.fullUrl is an absolute URI (https://hl7.org/fhir/R4/bundle-definitions.html#Bundle.entry.fullUrl).
        var bundle = Transaction(
            Post(fullUrl, new Patient { Id = "foo" }),
            Post(null, NewProvenance("Patient/foo")));

        var exception = await Assert.ThrowsAsync<SparkException>(() => _transactionService.HandleTransactionAsync(bundle, _interactionHandler));

        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
    }

    [Fact]
    public async Task Transaction_CircularReferences_AreUpdatedToAssignedIds()
    {
        var first = new Patient { Id = "a" };
        var second = new Patient { Id = "b" };
        first.Link.Add(new Patient.LinkComponent { Other = new ResourceReference("Patient/b"), Type = Patient.LinkType.Seealso });
        second.Link.Add(new Patient.LinkComponent { Other = new ResourceReference("Patient/a"), Type = Patient.LinkType.Seealso });
        var bundle = Transaction(
            Post($"{Base}/Patient/a", first),
            Post($"{Base}/Patient/b", second));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        var patients = result.Select(r => r.Item1.Resource).OfType<Patient>().ToList();
        AssertReferencesResource(patients[0].Link.Single().Other, "Patient", patients[1].Id);
        AssertReferencesResource(patients[1].Link.Single().Other, "Patient", patients[0].Id);
    }

    [Fact]
    public async Task Transaction_ConditionalCreateMatchingExistingResource_ReferenceIsUpdatedToExistingId()
    {
        _searchService
            .Setup(s => s.GetSearchResultsAsync("Patient", It.IsAny<SearchParams>()))
            .ReturnsAsync(new SearchResults { "Patient/existing" });

        var patientEntry = Post($"{Base}/Patient/a2", new Patient { Id = "a2" });
        patientEntry.Request.IfNoneExist = "identifier=http://acme.org/xds/patients|89765a87b";
        var bundle = Transaction(
            patientEntry,
            Post(null, NewProvenance("Patient/a2")));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        AssertReferencesResource(Single<Provenance>(result).Target.Single(), "Patient", "existing");
    }

    [Fact]
    public async Task Transaction_ConditionalCreateWithGuidFullUrlMatchingExistingResource_ReferenceIsUpdatedToExistingId()
    {
        _searchService
            .Setup(s => s.GetSearchResultsAsync("Patient", It.IsAny<SearchParams>()))
            .ReturnsAsync(new SearchResults { "Patient/existing" });

        const string patientFullUrl = "urn:guid:9a3c6f0e-5b1d-4c2a-8e7f-1d2b3c4d5e6f";
        var patientEntry = Post(patientFullUrl, new Patient());
        patientEntry.Request.IfNoneExist = "identifier=http://acme.org/xds/patients|89765a87b";
        var bundle = Transaction(
            patientEntry,
            Post(null, NewProvenance(patientFullUrl)));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        AssertReferencesResource(Single<Provenance>(result).Target.Single(), "Patient", "existing");
    }

    [Theory]
    [InlineData("urn:uuid:5f1c2a7e-0d3b-4b8e-9a1f-6c2d7e8f9a0b")]
    [InlineData("urn:guid:5f1c2a7e-0d3b-4b8e-9a1f-6c2d7e8f9a0b")]
    [InlineData("cid:patient-1@example.org")]
    public async Task Transaction_TemporaryReferenceWithoutMatchingEntry_IsRejected(string dangling)
    {
        // A temporary id only resolves within the transaction (https://hl7.org/fhir/R4/references.html#literal).
        var bundle = Transaction(
            Post("urn:uuid:9a3c6f0e-5b1d-4c2a-8e7f-1d2b3c4d5e6f", new Patient()),
            Post(null, NewProvenance(dangling)));

        var exception = await Assert.ThrowsAsync<SparkException>(() => _transactionService.HandleTransactionAsync(bundle, _interactionHandler));

        Assert.Equal(HttpStatusCode.Conflict, exception.StatusCode);
    }

    [Fact]
    public async Task Transaction_TemporaryUriWithoutMatchingEntry_IsLeftUntouched()
    {
        // A uri value is not a reference, so it does not have to point to an entry.
        const string source = "urn:uuid:5f1c2a7e-0d3b-4b8e-9a1f-6c2d7e8f9a0b";
        var patient = new Patient { Meta = new Meta { Source = source } };
        var bundle = Transaction(Post(null, patient));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        Assert.Equal(source, Single<Patient>(result).Meta.Source);
    }

    [Fact]
    public async Task Transaction_TemporaryReferenceToPutEntry_IsLeftUntouched()
    {
        // Documents current behaviour: a temporary fullUrl is only mapped for a POSTed entry, so a reference to
        // the fullUrl of a PUT is stored as is. It points to an entry in the bundle, so it is not rejected.
        const string patientFullUrl = "urn:uuid:9a3c6f0e-5b1d-4c2a-8e7f-1d2b3c4d5e6f";
        var put = new Bundle.EntryComponent
        {
            FullUrl = patientFullUrl,
            Resource = new Patient { Id = "foo" },
            Request = new Bundle.RequestComponent { Method = Bundle.HTTPVerb.PUT, Url = "Patient/foo" },
        };
        var bundle = Transaction(put, Post(null, NewProvenance(patientFullUrl)));

        var result = await _transactionService.HandleTransactionAsync(bundle, _interactionHandler);

        Assert.Equal(patientFullUrl, Single<Provenance>(result).Target.Single().Reference);
    }

    [Fact]
    public void Create_TemporaryReference_IsLeftUntouched()
    {
        // Outside a transaction there are no entries to resolve against, so the reference is stored as is.
        const string reference = "urn:uuid:5f1c2a7e-0d3b-4b8e-9a1f-6c2d7e8f9a0b";
        var entry = Entry.POST(Key.Create("Provenance"), NewProvenance(reference));

        _transfer.Internalize(entry);

        Assert.Equal(reference, ((Provenance)entry.Resource).Target.Single().Reference);
    }

    private static Bundle Transaction(params Bundle.EntryComponent[] entries)
    {
        var bundle = new Bundle { Type = Bundle.BundleType.Transaction };
        bundle.Entry.AddRange(entries);
        return bundle;
    }

    private static Bundle.EntryComponent Post(string fullUrl, Resource resource) => new()
    {
        FullUrl = fullUrl,
        Resource = resource,
        Request = new Bundle.RequestComponent { Method = Bundle.HTTPVerb.POST, Url = resource.TypeName },
    };

    private static Provenance NewProvenance(string target) => new()
    {
        Target = { new ResourceReference(target) },
        Recorded = DateTimeOffset.Parse("2020-11-28T10:32:20.114Z", CultureInfo.InvariantCulture),
    };

    private static Observation NewObservation(string subject) => new()
    {
        Status = ObservationStatus.Final,
        Subject = new ResourceReference(subject),
    };

    private static CodeSystem NewCodeSystem(string url) => new() { Url = url };

    private static T Single<T>(IList<Tuple<Entry, FhirResponse>> result) where T : Resource =>
        result.Select(r => r.Item1.Resource).OfType<T>().Single();

    private static void AssertReferencesResource(ResourceReference reference, string typeName, string resourceId)
    {
        Assert.NotNull(reference?.Reference);
        // Externalized references may be absolute; compare on the trailing "Type/id" segment.
        Assert.EndsWith($"{typeName}/{resourceId}", reference?.Reference);
    }

    /// <summary>Stands in for the store: accepts every interaction and echoes the resource back.</summary>
    private class EchoInteractionHandler : IInteractionHandler
    {
        public Task<FhirResponse> HandleInteractionAsync(Entry interaction)
        {
            return Task.FromResult(new FhirResponse(HttpStatusCode.Created, interaction.Key, interaction.Resource));
        }
    }

    private class SequentialIdentityGenerator : IIdentityGenerator
    {
        private int _next = 1000;

        public string NextResourceId(Resource resource) => (++_next).ToString(CultureInfo.InvariantCulture);

        public string NextVersionId(string resourceIdentifier) => "1";

        public string NextVersionId(string resourceType, string resourceIdentifier) => "1";
    }
}
