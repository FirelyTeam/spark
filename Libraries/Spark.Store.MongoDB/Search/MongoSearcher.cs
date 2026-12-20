/*
 * Copyright (c) 2014-2018, Firely <info@fire.ly>
 * Copyright (c) 2019-2025, Incendi <info@incendi.no>
 *
 * SPDX-License-Identifier: BSD-3-Clause
 */

using Hl7.Fhir.Model;
using Hl7.Fhir.Rest;
using Hl7.Fhir.Utility;
using MongoDB.Bson;
using MongoDB.Driver;
using Spark.Engine.Core;
using Spark.Engine.Search;
using Spark.Engine.Search.Types;
using Spark.Engine.Store;
using Spark.Engine.Store.Interfaces;
using Spark.Store.MongoDB.Search.Common;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SM = Spark.Engine.Search.Model;

namespace Spark.Store.MongoDB.Search;

public class MongoSearcher
{
    private readonly IMongoCollection<BsonDocument> _collection;
    private readonly ILocalhost _localhost;
    private readonly IFhirModel _fhirModel;
    private readonly IDatabaseMigrationService _databaseMigrationService;
    private readonly IReferenceNormalizationService _referenceNormalizationService;

    public MongoSearcher(
        MongoIndexStore mongoIndexStore,
        ILocalhost localhost,
        IFhirModel fhirModel,
        IReferenceNormalizationService referenceNormalizationService,
        IDatabaseMigrationService databaseMigrationService)
    {
        _collection = mongoIndexStore.Collection;
        _localhost = localhost;
        _fhirModel = fhirModel;
        _databaseMigrationService = databaseMigrationService ??
                                    throw new ArgumentNullException(nameof(databaseMigrationService));
        _referenceNormalizationService = referenceNormalizationService;
    }

    [Obsolete(
        "Use MongoSearcher(MongoIndexStore, ILocalhost, IFhirModel, IReferenceNormalizationService, IDatabaseMigrationService) instead."
    )]
    public MongoSearcher(MongoIndexStore mongoIndexStore, ILocalhost localhost, IFhirModel fhirModel, 
        IReferenceNormalizationService referenceNormalizationService = null)
    {
        _collection = mongoIndexStore.Collection;
        _localhost = localhost;
        _fhirModel = fhirModel;
        _referenceNormalizationService = referenceNormalizationService;
    }

    private List<BsonValue> CollectKeys(FilterDefinition<BsonDocument> query)
    {
        var cursor = _collection.Find(query)
            .Project(Builders<BsonDocument>.Projection.Include(InternalField.ID));
            
        return cursor
            .ToEnumerable()
            .Select(doc => doc.GetValue(InternalField.ID))
            .ToList();
    }

    private async Task<List<BsonValue>> CollectKeysAsync(FilterDefinition<BsonDocument> query)
    {
        var result = new List<BsonValue>();
        await _collection.Find(query)
            .Project(Builders<BsonDocument>.Projection.Include(InternalField.ID))
            .ForEachAsync(doc =>
            {
                result.Add(doc.GetValue(InternalField.ID));
            });

        return result;
    }
    private List<BsonValue> CollectSelfLinks(FilterDefinition<BsonDocument> query, SortDefinition<BsonDocument> sortBy)
    {
        var cursor = _collection.Find(query);

        if (sortBy != null)
        {
            cursor.Sort(sortBy);
        }

        cursor = cursor.Project(Builders<BsonDocument>.Projection.Include(InternalField.SELF_LINK));

        return cursor.ToEnumerable().Select(doc => doc.GetValue(InternalField.SELF_LINK)).ToList();
    }

    private async Task<List<BsonValue>> CollectSelfLinksAsync(FilterDefinition<BsonDocument> query, SortDefinition<BsonDocument> sortBy)
    {
        var result = new List<BsonValue>();
        var queryable = _collection.Find(query)
            .Project(Builders<BsonDocument>.Projection.Include(InternalField.SELF_LINK));
            
        if (sortBy != null)
        {
            queryable = queryable.Sort(sortBy);
        }

        await queryable.ForEachAsync(doc =>
        {
            result.Add(doc.GetValue(InternalField.SELF_LINK));
        });

        return result;
    }

    private SearchResults KeysToSearchResults(IEnumerable<BsonValue> keys)
    {
        var results = new SearchResults();

        if (keys.Count() > 0)
        {
            var cursor = _collection.Find(
                    Builders<BsonDocument>.Filter.In(InternalField.ID, keys))
                .Project(Builders<BsonDocument>.Projection.Include(InternalField.ID))
                .ToEnumerable();

            foreach (BsonDocument document in cursor)
            {
                string id = document.GetValue(InternalField.SELF_LINK).ToString();
                //Uri rid = new Uri(id, UriKind.Relative); // NB. these MUST be relative paths. If not, the data at time of input was wrong 
                results.Add(id);
            }
            results.MatchCount = results.Count();
        }
        return results;
    }

    internal SearchIndexMigrationState MigrationState =>
        _databaseMigrationService?.GetSearchIndexMigrationState()
        ?? SearchIndexMigrationState.None;

    private List<BsonValue> CollectKeys(string resourceType, IEnumerable<Criterium> criteria, int level = 0)
    {
        return CollectKeys(resourceType, criteria, null, level);
    }

    private async Task<List<BsonValue>> CollectKeysAsync(string resourceType, IEnumerable<Criterium> criteria, int level = 0)
    {
        return await CollectKeysAsync(resourceType, criteria, null, level).ConfigureAwait(false);
    }

    private List<BsonValue> CollectKeys(string resourceType, IEnumerable<Criterium> criteria, SearchResults results, int level)
    {
        Dictionary<Criterium, Criterium> closedCriteria = CloseChainedCriteria(resourceType, criteria, results, level);

        //All chained criteria are 'closed' or 'rolled up' to something like subject IN (id1, id2, id3), so now we AND them with the rest of the criteria.
        FilterDefinition<BsonDocument> resultQuery = CreateMongoQuery(resourceType, results, level, closedCriteria);

        return CollectKeys(resultQuery);
    }

    private async Task<List<BsonValue>> CollectKeysAsync(string resourceType, IEnumerable<Criterium> criteria, SearchResults results, int level)
    {
        Dictionary<Criterium, Criterium> closedCriteria = await CloseChainedCriteriaAsync(resourceType, criteria, results, level).ConfigureAwait(false);

        //All chained criteria are 'closed' or 'rolled up' to something like subject IN (id1, id2, id3), so now we AND them with the rest of the criteria.
        FilterDefinition<BsonDocument> resultQuery = CreateMongoQuery(resourceType, results, level, closedCriteria);

        return await CollectKeysAsync(resultQuery).ConfigureAwait(false);
    }

    private List<BsonValue> CollectSelfLinks(string resourceType, IEnumerable<Criterium> criteria, SearchResults results, int level, IList<(string, SortOrder)> sortItems)
    {
        Dictionary<Criterium, Criterium> closedCriteria = CloseChainedCriteria(resourceType, criteria, results, level);

        //All chained criteria are 'closed' or 'rolled up' to something like subject IN (id1, id2, id3), so now we AND them with the rest of the criteria.
        FilterDefinition<BsonDocument> resultQuery = CreateMongoQuery(resourceType, results, level, closedCriteria);
        SortDefinition<BsonDocument> sortBy = CreateSortBy(sortItems);
        return CollectSelfLinks(resultQuery, sortBy);
    }

    private async Task<List<BsonValue>> CollectSelfLinksAsync(string resourceType, IEnumerable<Criterium> criteria, SearchResults results, int level, IList<(string, SortOrder)> sortItems )
    {
        Dictionary<Criterium, Criterium> closedCriteria = await CloseChainedCriteriaAsync(resourceType, criteria, results, level).ConfigureAwait(false);

        //All chained criteria are 'closed' or 'rolled up' to something like subject IN (id1, id2, id3), so now we AND them with the rest of the criteria.
        FilterDefinition<BsonDocument> resultQuery = CreateMongoQuery(resourceType, results, level, closedCriteria);
        SortDefinition<BsonDocument> sortBy = CreateSortBy(sortItems);
        return await CollectSelfLinksAsync(resultQuery, sortBy).ConfigureAwait(false);
    }

    private static SortDefinition<BsonDocument> CreateSortBy(IList<(string, SortOrder)> sortItems)
    {
        if (sortItems.Any() == false)
            return null;

        SortDefinition<BsonDocument> sortDefinition;
        var first = sortItems.FirstOrDefault();
        if (first.Item2 == SortOrder.Ascending)
        {
            sortDefinition = Builders<BsonDocument>.Sort.Ascending(first.Item1);
        }
        else
        {
            sortDefinition = Builders<BsonDocument>.Sort.Descending(first.Item1);
        }
        sortItems.Remove(first);
        foreach (var sortItem in sortItems)
        {
            if (sortItem.Item2 == SortOrder.Ascending)
            {
                sortDefinition = sortDefinition.Ascending(sortItem.Item1);
            }
            else
            {
                sortDefinition = sortDefinition.Descending(sortItem.Item1);
            }
        }
        return sortDefinition;

    }

    private FilterDefinition<BsonDocument> CreateMongoQuery(
        string resourceType,
        SearchResults results,
        int level,
        Dictionary<Criterium, Criterium> closedCriteria)
    {
        FilterDefinition<BsonDocument> resultQuery = CriteriaMongoExtensions.ResourceFilter(resourceType, level);
        SearchIndexMigrationState migrationState = MigrationState;
        if (closedCriteria.Count > 0)
        {
            var criteriaQueries = new List<FilterDefinition<BsonDocument>>();
            foreach (var crit in closedCriteria)
            {
                if (crit.Value != null)
                {
                    try
                    {
                        criteriaQueries.Add(crit.Value.ToFilter(resourceType, migrationState));
                    }
                    catch (ArgumentException ex)
                    {
                        if (results == null) throw; //The exception *will* be caught on the highest level.
                        results.AddIssue(String.Format("Parameter [{0}] was ignored for the reason: {1}.", crit.Key.ToString(), ex.Message), OperationOutcome.IssueSeverity.Warning);
                        results.UsedCriteria.Remove(crit.Key);
                    }
                }
            }
            if (criteriaQueries.Count > 0)
            {
                FilterDefinition<BsonDocument> criteriaQuery = Builders<BsonDocument>.Filter.And(criteriaQueries);
                resultQuery = Builders<BsonDocument>.Filter.And(resultQuery, criteriaQuery);
            }
        }

        return resultQuery;
    }

    private Dictionary<Criterium, Criterium> CloseChainedCriteria(string resourceType, IEnumerable<Criterium> criteria, SearchResults results, int level)
    {
        //Mapping of original criterium and closed criterium, the former to be able to exclude it if it errors later on.
        var closedCriteria = new Dictionary<Criterium, Criterium>();
        foreach (var c in criteria)
        {
            if (c.Operator == Operator.CHAIN)
            {
                try
                {
                    closedCriteria.Add(c.Clone(), CloseCriterium(c, resourceType, level));
                    //CK: We don't pass the SearchResults on to the (recursive) CloseCriterium. We catch any exceptions only on the highest level.
                }
                catch (UnknownSearchParameterException ex)
                {
                    if (results == null) throw; //The exception *will* be caught on the highest level.
                    results.AddIssue(String.Format("Parameter [{0}] was ignored for the reason: {1}.", c, ex.Message), OperationOutcome.IssueSeverity.Warning);
                    results.UsedCriteria.Remove(c);
                }
            }
            else
            {
                //If it is not a chained criterium, we don't need to 'close' it, so it is said to be 'closed' already.
                closedCriteria.Add(c, c);
            }
        }

        return closedCriteria;
    }

    private async Task<Dictionary<Criterium, Criterium>> CloseChainedCriteriaAsync(string resourceType, IEnumerable<Criterium> criteria, SearchResults results, int level)
    {
        //Mapping of original criterium and closed criterium, the former to be able to exclude it if it errors later on.
        var closedCriteria = new Dictionary<Criterium, Criterium>();
        foreach (var c in criteria)
        {
            if (c.Operator == Operator.CHAIN)
            {
                try
                {
                    closedCriteria.Add(c.Clone(), await CloseCriteriumAsync(c, resourceType, level).ConfigureAwait(false));
                    //CK: We don't pass the SearchResults on to the (recursive) CloseCriterium. We catch any exceptions only on the highest level.
                }
                catch (UnknownSearchParameterException ex)
                {
                    if (results == null) throw; //The exception *will* be caught on the highest level.
                    results.AddIssue(String.Format("Parameter [{0}] was ignored for the reason: {1}.", c, ex.Message), OperationOutcome.IssueSeverity.Warning);
                    results.UsedCriteria.Remove(c);
                }
            }
            else
            {
                //If it is not a chained criterium, we don't need to 'close' it, so it is said to be 'closed' already.
                closedCriteria.Add(c, c);
            }
        }

        return closedCriteria;
    }

    /// <summary>
    /// CloseCriterium("patient.name=\"Teun\"") -> "patient IN (id1,id2)"
    /// </summary>
    /// <param name="resourceType"></param>
    /// <param name="crit"></param>
    /// <returns></returns>
    private Criterium CloseCriterium(Criterium crit, string resourceType, int level)
    {

        List<string> targeted = crit.GetTargetedReferenceTypes(_fhirModel.SearchParameters, resourceType);
        List<string> allKeys = new List<string>();
        var errors = new List<Exception>();
        foreach (var target in targeted)
        {
            try
            {
                Criterium innerCriterium = (Criterium)crit.Operand;
                // Recursive call to CollectKeys!
                var keys = CollectKeys(target, new List<Criterium> { innerCriterium }, ++level);
                allKeys.AddRange(keys.Select(k => k.ToString()));
            }
            catch (UnknownSearchParameterException ex)
            {
                // Tolerate a target that doesn't declare the parameter; any other failure must surface.
                errors.Add(ex);
            }
        }
        if (errors.Count == targeted.Count())
        {
            //It is possible that some of the targets don't support the current parameter. But if none do, there is a serious problem.
            throw new UnknownSearchParameterException(String.Format("None of the possible target resources support querying for parameter {0}", crit.ParamName));
        }
        crit.Operator = Operator.IN;
        crit.Operand = new ChoiceValue(allKeys.Select(k => new UntypedValue(k)));
        return crit;
    }

    /// <summary>
    /// CloseCriterium("patient.name=\"Teun\"") -> "patient IN (id1,id2)"
    /// </summary>
    /// <param name="resourceType"></param>
    /// <param name="crit"></param>
    /// <returns></returns>
    private async Task<Criterium> CloseCriteriumAsync(Criterium crit, string resourceType, int level)
    {

        List<string> targeted = crit.GetTargetedReferenceTypes(_fhirModel.SearchParameters, resourceType);
        List<string> allKeys = new List<string>();
        var errors = new List<Exception>();
        foreach (var target in targeted)
        {
            try
            {
                Criterium innerCriterium = (Criterium)crit.Operand;
                // Recursive call to CollectKeys!
                var keys = await CollectKeysAsync(target, new List<Criterium> { innerCriterium }, ++level).ConfigureAwait(false);
                allKeys.AddRange(keys.Select(k => k.ToString()));
            }
            catch (UnknownSearchParameterException ex)
            {
                // Tolerate a target that doesn't declare the parameter; any other failure must surface.
                errors.Add(ex);
            }
        }
        if (errors.Count == targeted.Count())
        {
            //It is possible that some of the targets don't support the current parameter. But if none do, there is a serious problem.
            throw new UnknownSearchParameterException(String.Format("None of the possible target resources support querying for parameter {0}", crit.ParamName));
        }
        crit.Operator = Operator.IN;
        crit.Operand = new ChoiceValue(allKeys.Select(k => new UntypedValue(k)));
        return crit;
    }

    /// <summary>
    /// Change something like Condition/subject:Patient=Patient/10014 
    /// to Condition/subject:Patient.internal_id=Patient/10014, so it is correctly handled as a chained parameter, 
    /// including the filtering on the type in the modifier (if any).
    /// </summary>
    /// <param name="criteria"></param>
    /// <param name="resourceType"></param>
    /// <returns></returns>
    private List<Criterium> NormalizeNonChainedReferenceCriteria(List<Criterium> criteria, string resourceType, SearchSettings searchSettings)
    {
        var result = new List<Criterium>();

        foreach (var crit in criteria)
        {
            var critSp = crit.FindSearchParamDefinition(resourceType);
            if (critSp != null && critSp.Type == SearchParamType.Reference && crit.Operator != Operator.CHAIN && crit.Modifier != Modifier.MISSING && crit.Modifier != Modifier.IDENTIFIER && crit.Operand != null)
            {
                if (_referenceNormalizationService != null &&
                    searchSettings.ShouldSkipReferenceCheck(resourceType, crit.ParamName))
                {
                    var normalizedCriteria = _referenceNormalizationService.GetNormalizedReferenceCriteria(crit);
                    if (normalizedCriteria != null)
                    {
                        result.Add(normalizedCriteria);
                    }
                    continue;
                }

                var subCrit = new Criterium
                {
                    Operator = crit.Operator
                };
                string modifier = crit.Modifier;

                //operand can be one of three things:
                //1. just the id: 10014 (in the index as internal_justid), with no modifier
                //2. just the id, but with a modifier that contains the type: Patient:10014
                //3. full id: [http://localhost:xyz/fhir/]Patient/10014 (in the index as internal_id):
                //  - might start with a host: http://localhost:xyz/fhir/Patient/100014
                //  - the type in the modifier (if present) is no longer relevant
                //And above that, you might have multiple identifiers with an IN operator. So we have to cater for that as well.
                //Because we cannot express an OR construct in Criterium, we have choose one situation for all identifiers. We inspect the first, to determine which situation is appropriate.

                //step 1: get the operand value, or - in the case of a Choice - the first operand value.
                string operand = null;
                if (crit.Operand is ChoiceValue)
                {
                    ChoiceValue choiceOperand = (crit.Operand as ChoiceValue);
                    if (!choiceOperand.Choices.Any())
                    {
                        continue; //Choice operator without choices: ignore it.
                    }
                    else
                    {
                        operand = (choiceOperand.Choices.First() as UntypedValue).Value;
                    }
                }
                else
                {
                    operand = (crit.Operand as UntypedValue).Value;
                }

                //step 2: determine which situation is accurate
                int situation = 3;
                if (!operand.Contains("/")) //Situation 1 or 2
                {
                    if (String.IsNullOrWhiteSpace(modifier)) // no modifier, so no info about the referenced type at all
                    {
                        situation = 1;
                    }
                    else //modifier contains the referenced type
                    {
                        situation = 2;
                    }
                }

                //step 3: create a subcriterium appropriate for every situation. 
                switch (situation)
                {
                    case 1:
                        subCrit.ParamName = InternalField.JUST_ID;
                        subCrit.Operand = crit.Operand;
                        break;
                    case 2:
                        subCrit.ParamName = InternalField.ID;
                        if (crit.Operand is ChoiceValue)
                        {
                            subCrit.Operand = new ChoiceValue(
                                (crit.Operand as ChoiceValue).Choices.Select(choice =>
                                    new UntypedValue(modifier + "/" + (choice as UntypedValue).Value))
                                .ToList());
                        }
                        else
                        {
                            subCrit.Operand = new UntypedValue(modifier + "/" + operand);
                        }
                        break;
                    default: //remove the base of the url if there is one and it matches this server
                        subCrit.ParamName = InternalField.ID;
                        if (crit.Operand is ChoiceValue)
                        {
                            subCrit.Operand = new ChoiceValue(
                                (crit.Operand as ChoiceValue).Choices.Select(choice =>
                                {
                                    Uri.TryCreate((choice as UntypedValue).Value, UriKind.RelativeOrAbsolute, out Uri uriOperand);
                                    var refUri = _localhost.RemoveBase(uriOperand); //Drop the first part if it points to our own server.
                                    return new UntypedValue(refUri.ToString().TrimStart(new char[] { '/' }));
                                }));
                        }
                        else
                        {
                            Uri.TryCreate(operand, UriKind.RelativeOrAbsolute, out Uri uriOperand);
                            var refUri = _localhost.RemoveBase(uriOperand); //Drop the first part if it points to our own server.
                            subCrit.Operand = new UntypedValue(refUri.ToString().TrimStart(['/']));
                        }
                        break;
                }

                var superCrit = new Criterium
                {
                    ParamName = crit.ParamName,
                    Modifier = crit.Modifier,
                    Operator = Operator.CHAIN,
                    Operand = subCrit
                };
                superCrit.SearchParameters.AddRange(crit.SearchParameters);

                result.Add(superCrit);
            }
            else result.Add(crit);
        }

        return result;
    }

    public SearchResults Search(
        string resourceType,
        SearchParams searchCommand,
        SearchSettings searchSettings = null)
    {
        if (searchSettings == null)
        {
            searchSettings = new SearchSettings();
        }

        SearchResults results = new SearchResults();

        var criteria = parseCriteria(resourceType, searchCommand, results);

        if (!results.HasErrors)
        {
            results.UsedCriteria = criteria.Select(c => c.Clone()).ToList();

            criteria = EnrichCriteriaWithSearchParameters(resourceType, results);

            var normalizedCriteria = NormalizeNonChainedReferenceCriteria(criteria, resourceType, searchSettings);
            var normalizeSortCriteria = NormalizeSortItems(resourceType, searchCommand);

            List<BsonValue> selfLinks = CollectSelfLinks(resourceType, normalizedCriteria, results, 0, normalizeSortCriteria);

            foreach (BsonValue selfLink in selfLinks)
            {
                results.Add(selfLink.ToString());
            }
            results.MatchCount = selfLinks.Count;
        }

        return results;
    }

    public async Task<SearchResults> SearchAsync(string resourceType, SearchParams searchCommand, SearchSettings searchSettings = null)
    {
        if (searchSettings == null)
        {
            searchSettings = new SearchSettings();
        }

        SearchResults results = new SearchResults();

        var criteria = parseCriteria(resourceType, searchCommand, results);

        if (!results.HasErrors)
        {
            results.UsedCriteria = criteria.Select(c => c.Clone()).ToList();

            criteria = EnrichCriteriaWithSearchParameters(resourceType, results);

            var normalizedCriteria = NormalizeNonChainedReferenceCriteria(criteria, resourceType, searchSettings);
            var normalizeSortCriteria = NormalizeSortItems(resourceType, searchCommand);

            List<BsonValue> selfLinks = await CollectSelfLinksAsync(resourceType, normalizedCriteria, results, 0, normalizeSortCriteria).ConfigureAwait(false);

            foreach (BsonValue selfLink in selfLinks)
            {
                results.Add(selfLink.ToString());
            }
            results.MatchCount = selfLinks.Count;
        }

        return results;
    }

    public async Task<long> CountAsync(string resourceType, SearchParams searchCommand, SearchSettings searchSettings = null)
    {
        searchSettings ??= new SearchSettings();

        SearchResults results = [];

        var criteria = parseCriteria(resourceType, searchCommand, results);

        if (results.HasErrors)
        {
            return 0;
        }

        results.UsedCriteria = criteria.Select(c => c.Clone()).ToList();
        criteria = EnrichCriteriaWithSearchParameters(resourceType, results);
        var normalizedCriteria = NormalizeNonChainedReferenceCriteria(criteria, resourceType, searchSettings);
        var closedCriteria = await CloseChainedCriteriaAsync(resourceType, normalizedCriteria, results, 0).ConfigureAwait(false);
        var filter = CreateMongoQuery(resourceType, results, 0, closedCriteria);

        return await _collection.CountDocumentsAsync(filter).ConfigureAwait(false);
    }

    private IList<(string, SortOrder)> NormalizeSortItems(string resourceType, SearchParams searchCommand)
    {
        var sortItems = searchCommand.Sort.Select(s => NormalizeSortItem(resourceType, s)).ToList();
        return sortItems;
    }


    private (string, SortOrder) NormalizeSortItem(string resourceType, (string, SortOrder) sortItem)
    {
        var definition = _fhirModel.FindSearchParameter(resourceType, sortItem.Item1);

        if (definition?.Type == SearchParamType.Token)
        {
            return (sortItem.Item1 + ".code", sortItem.Item2);
        }
        if (definition?.Type == SearchParamType.Date)
        {
            return (sortItem.Item1 + ".start", sortItem.Item2);
        }
        if (definition?.Type == SearchParamType.Quantity)
        {
            return (sortItem.Item1 + ".value", sortItem.Item2);
        }
        return sortItem;
    }

    public SearchResults GetReverseIncludes(IList<IKey> keys, IList<string> revIncludes)
    {
        BsonString[] internalIds = keys.Select(k => BsonString.Create(String.Format("{0}/{1}", k.TypeName, k.ResourceId))).ToArray();

        SearchResults results = new SearchResults();

        if (keys != null && revIncludes != null)
        {
            var riQueries = new List<FilterDefinition<BsonDocument>>();

            foreach (var revInclude in revIncludes)
            {
                var ri = SM.ReverseInclude.Parse(revInclude);
                if (!ri.SearchPath.Contains(".")) //for now, leave out support for chained revIncludes. There aren't that many anyway.
                {
                    riQueries.Add(
                        Builders<BsonDocument>.Filter.And(
                            Builders<BsonDocument>.Filter.Eq(InternalField.RESOURCE, ri.ResourceType)
                            , Builders<BsonDocument>.Filter.In(ri.SearchPath, internalIds)));
                }
            }

            if (riQueries.Count > 0)
            {
                var revIncludeQuery = Builders<BsonDocument>.Filter.Or(riQueries);
                var resultKeys = CollectKeys(revIncludeQuery);
                results = KeysToSearchResults(resultKeys);
            }
        }
        return results;
    }

    public async Task<SearchResults> GetReverseIncludesAsync(IList<IKey> keys, IList<string> revIncludes)
    {
        SearchResults results = new SearchResults();

        if (keys != null && revIncludes != null)
        {
            foreach (var revInclude in revIncludes)
            {
                var ri = SM.ReverseInclude.Parse(revInclude);
                if (!ri.SearchPath.Contains(".")) //for now, leave out support for chained revIncludes. There aren't that many anyway.
                {
                    var searchParamter = _fhirModel.FindSearchParameter(ri.ResourceType, ri.SearchPath);
                    if (searchParamter == null || searchParamter.Type != SearchParamType.Reference)
                    {
                        continue;
                    }

                    // The optional third directive component is "a specific resource type (for when a search
                    // parameter refers to references of multiple types)"
                    // (https://hl7.org/fhir/search.html#revinclude), so only frontier keys of that type may
                    // start the join.
                    IEnumerable<IKey> joinKeys = ri.TargetType is null
                        ? keys
                        : keys.Where(k => k.TypeName == ri.TargetType);

                    BsonString[] internalIds = joinKeys.Select(k => BsonString.Create(String.Format("{0}/{1}", k.TypeName, k.ResourceId))).ToArray();
                    if (internalIds.Length == 0)
                    {
                        continue;
                    }

                    var queries = new List<FilterDefinition<BsonDocument>>
                    {
                        Builders<BsonDocument>.Filter.Eq(InternalField.RESOURCE, ri.ResourceType),
                        Builders<BsonDocument>.Filter.In(ri.SearchPath, internalIds)
                    };

                    // Avoid using Or queries as indexes do not hit
                    var revIncludeQuery = Builders<BsonDocument>.Filter.And(queries);
                    List<BsonValue> selfLinks = await CollectSelfLinksAsync(revIncludeQuery, null);
                    foreach (BsonValue selfLink in selfLinks)
                    {
                        results.Add(selfLink.ToString());
                    }
                }
            }
        }

        return results;
    }

    private bool TryEnrichCriteriumWithSearchParameters(Criterium criterium, string resourceType)
    {
        var sp = _fhirModel.FindSearchParameter(resourceType, criterium.ParamName);
        if (sp == null)
        {
            return false;
        }

        var result = true;

        criterium.SearchParameters.Add(sp);

        if (criterium.Operator == Operator.CHAIN)
        {
            var subCrit = (Criterium)(criterium.Operand);
            bool subCritResult = false;
            foreach (var targetResourceType in criterium.SearchParameters.SelectMany(spd => spd.Target))
            {
                var typeName = targetResourceType.GetLiteral();
                // We're ok if at least one of the target types has this searchparameter.
                subCritResult |= TryEnrichCriteriumWithSearchParameters(subCrit, typeName);
            }
            result &= subCritResult;
        }
        return result;
    }
    private List<Criterium> EnrichCriteriaWithSearchParameters(string resourceType, SearchResults results)
    {
        var result = new List<Criterium>();
        var notUsed = new List<Criterium>();
        foreach (var crit in results.UsedCriteria)
        {
            if (TryEnrichCriteriumWithSearchParameters(crit, resourceType))
            {
                result.Add(crit);
            }
            else
            {
                notUsed.Add(crit);
                results.AddIssue(
                    $"Parameter with name {crit.ParamName} is not supported for resource type {resourceType}.",
                    OperationOutcome.IssueSeverity.Warning,
                    OperationOutcome.IssueType.NotSupported
                );
            }
        }

        results.UsedCriteria = results.UsedCriteria.Except(notUsed).ToList();

        return result;
    }

    private List<Criterium> parseCriteria(string resourceType, SearchParams searchCommand, SearchResults results)
    {
        var result = new List<Criterium>();
        foreach (var parameter in searchCommand.Parameters)
        {
                var criteria = Criterium.Parse(_fhirModel.SearchParameters, resourceType, parameter.Item1, parameter.Item2);
                if (criteria == null)
                {
                    results.AddIssue(
                        $"Parameter [{parameter}] could not be parsed for resource type {resourceType}.",
                        OperationOutcome.IssueSeverity.Warning,
                        OperationOutcome.IssueType.NotSupported
                    );
                }
                else
                {
                    result.Add(criteria);
                }
        }

        return result;
    }
}
