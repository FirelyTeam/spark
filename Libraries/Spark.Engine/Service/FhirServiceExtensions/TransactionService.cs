/* 
 * Copyright (c) 2016-2018, Firely <info@fire.ly>
 * Copyright (c) 2021-2025, Incendi <info@incendi.no>
 * 
 * SPDX-License-Identifier: BSD-3-Clause
 */

using Hl7.Fhir.Model;
using Spark.Engine.Core;
using Spark.Engine.Extensions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Spark.Engine.Service.FhirServiceExtensions;

public class TransactionService : ITransactionService
{
    private readonly ILocalhost _localhost;
    private readonly ITransfer _transfer;
    private readonly ISearchService _searchService;

    public TransactionService(ILocalhost localhost, ITransfer transfer, ISearchService searchService)
    {
        _localhost = localhost;
        _transfer = transfer;
        _searchService = searchService;
    }

    private FhirResponse MergeFhirResponse(FhirResponse previousResponse, FhirResponse response)
    {
        if (previousResponse == null)
            return response;
        if (!response.IsValid)
            return response;
        if(response.StatusCode != previousResponse.StatusCode)
            throw new Exception("Incompatible responses");
        if (response.Key != null && previousResponse.Key != null && response.Key.Equals(previousResponse.Key) == false)
            throw new Exception("Incompatible responses");
        if((response.Key != null && previousResponse.Key== null) || (response.Key == null && previousResponse.Key != null))
            throw new Exception("Incompatible responses");
        return response;
    }

    private void AddMappingsForOperation(Mapper<string, IKey> mapper, ResourceManipulationOperation operation, IList<Entry> interactions)
    {
        if(mapper == null)
            return;
        if (interactions.Count() == 1)
        {
            Entry entry = interactions.First();
            if (!entry.Key.Equals(operation.OperationKey))
            {
                if (_localhost.GetKeyKind(operation.OperationKey) == KeyKind.Temporary)
                {
                    mapper.Remap(operation.OperationKey.ResourceId, entry.Key.WithoutVersion());
                }
                else
                {
                    mapper.Remap(operation.OperationKey.ToString(), entry.Key.WithoutVersion());
                }
            }
        }
    }

    /// <summary>
    /// Carries the bundle entry's fullUrl over to its interaction so references to it can be resolved
    /// (https://hl7.org/fhir/R4/bundle.html#references). New ids for created resources are mapped by
    /// <see cref="Import"/>; a conditional create that matched an existing resource is mapped here.
    /// </summary>
    private static void AddFullUrl(Mapper<string, IKey> mapper, Bundle.EntryComponent entryComponent, IList<Entry> interactions)
    {
        if (interactions.Count != 1 || string.IsNullOrEmpty(entryComponent.FullUrl))
            return;

        Entry entry = interactions[0];
        entry.FullUrl = entryComponent.FullUrl;

        if (entryComponent.Request?.Method == Bundle.HTTPVerb.POST && entry.Method == Bundle.HTTPVerb.GET)
        {
            string fullUrl = BundleFullUrl.Normalize(entryComponent.FullUrl, out _);
            if (fullUrl != null)
            {
                mapper.Remap(fullUrl, entry.Key.WithoutVersion());
            }
        }
    }

    private async Task<IList<Tuple<Entry, FhirResponse>>> HandleTransactionAsync(IList<Entry> interactions, IInteractionHandler interactionHandler, Mapper<string, IKey> mapper)
    {
        List<Tuple<Entry, FhirResponse>> responses = new List<Tuple<Entry, FhirResponse>>();

        _transfer.Internalize(interactions, mapper);

        foreach (Entry interaction in interactions)
        {
            FhirResponse response = await interactionHandler.HandleInteractionAsync(interaction).ConfigureAwait(false);
            if (!response.IsValid)
            {
                throw new Exception($"Unsuccessful response to interaction {interaction}: {response}");
            }
            interaction.Resource = response.Resource;
            response.Resource = null;

            responses.Add(new Tuple<Entry, FhirResponse>(interaction, response));
        }

        _transfer.Externalize(interactions);
        return responses;
    }

    public Task<FhirResponse> HandleTransactionAsync(ResourceManipulationOperation operation, IInteractionHandler interactionHandler)
    {
        return HandleOperationAsync(operation, interactionHandler);
    }

    public async Task<FhirResponse> HandleOperationAsync(ResourceManipulationOperation operation, IInteractionHandler interactionHandler, Mapper<string, IKey> mapper = null)
    {
        IList<Entry> interactions = operation.GetEntries().ToList();
        if(mapper != null)
            _transfer.Internalize(interactions, mapper);

        FhirResponse response = null;
        foreach (Entry interaction in interactions)
        {
            response = MergeFhirResponse(response, await interactionHandler.HandleInteractionAsync(interaction).ConfigureAwait(false));
            if (!response.IsValid) throw new Exception();
            interaction.Resource = response.Resource;
        }

        _transfer.Externalize(interactions);

        return response;
    }

    public async Task<IList<Tuple<Entry, FhirResponse>>> HandleTransactionAsync(Bundle bundle, IInteractionHandler interactionHandler)
    {
        if (interactionHandler == null)
        {
            throw new InvalidOperationException("Unable to run transaction operation");
        }

        // Create a new list of EntryComponent according to FHIR transaction processing rules
        var entryComponents = new List<Bundle.EntryComponent>();
        entryComponents.AddRange(bundle.Entry.Where(e => e.Request.Method == Bundle.HTTPVerb.DELETE));
        entryComponents.AddRange(bundle.Entry.Where(e => e.Request.Method == Bundle.HTTPVerb.POST));
        entryComponents.AddRange(bundle.Entry.Where(e => e.Request.Method == Bundle.HTTPVerb.PUT || e.Request.Method == Bundle.HTTPVerb.PATCH));
        entryComponents.AddRange(bundle.Entry.Where(e => e.Request.Method == Bundle.HTTPVerb.GET));

        var entries = new List<Entry>();
        Mapper<string, IKey> mapper = new Mapper<string, IKey>();

        foreach (var entryComponent in entryComponents)
        {
            var operation = await ResourceManipulationOperationFactory.GetManipulationOperationAsync(entryComponent, _localhost, _searchService).ConfigureAwait(false);
            IList<Entry> atomicOperations = operation.GetEntries().ToList();
            AddMappingsForOperation(mapper, operation, atomicOperations);
            AddFullUrl(mapper, entryComponent, atomicOperations);
            entries.AddRange(atomicOperations);
        }

        return await HandleTransactionAsync(entries, interactionHandler, mapper).ConfigureAwait(false);
    }

    public async Task<IList<Tuple<Entry, FhirResponse>>> HandleTransactionAsync(IList<Entry> interactions, IInteractionHandler interactionHandler)
    {
        return interactionHandler == null
            ? throw new InvalidOperationException("Unable to run transaction operation")
            : await HandleTransactionAsync(interactions, interactionHandler, null).ConfigureAwait(false);
    }
}
