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
    private readonly Mapper<string, IKey> _mapper;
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
        }
    }

    private void InternalizeReferences()
    {
        foreach (Entry entry in _entries)
        {
            InternalizeReferences(entry.Resource, BundleFullUrl.GetRestfulBase(entry.FullUrl));
        }
    }

    /// <summary>
    /// Records that the bundle entry identified by <see cref="Entry.FullUrl"/> was assigned <paramref name="assignedKey"/>,
    /// so references to that fullUrl elsewhere in the bundle can be updated.
    /// </summary>
    private void AddFullUrlMapping(Entry entry, IKey assignedKey)
    {
        if (entry.Method != Bundle.HTTPVerb.POST)
            return;

        string fullUrl = BundleFullUrl.Normalize(entry.FullUrl, out _);
        if (fullUrl == null)
            return;

        _mapper.Remap(fullUrl, assignedKey.WithoutVersion());
        if (!string.IsNullOrEmpty(assignedKey.VersionId))
        {
            _assignedVersions[fullUrl] = assignedKey.VersionId;
        }
    }

    private IKey Remap(Resource resource)
    {
        Key newKey = _generator.NextKey(resource).WithoutBase();
        AddKeyToInternalMapping(resource.ExtractKey(), newKey);
        return newKey;
    }

    private IKey RemapHistoryOnly(IKey key)
    {
        IKey newKey = _generator.NextHistoryKey(key).WithoutBase();
        AddKeyToInternalMapping(key, newKey);
        return newKey;
    }

    private void AddKeyToInternalMapping(IKey localKey, IKey generatedKey)
    {
        if (_localhost.GetKeyKind(localKey) == KeyKind.Temporary)
        {
            _mapper.Remap(localKey.ResourceId, generatedKey.WithoutVersion());
        }
        else
        {
            _mapper.Remap(localKey.ToString(), generatedKey.WithoutVersion());
        }
    }

    private void InternalizeKey(Entry entry)
    {
        IKey key = entry.Key;

        switch (_localhost.GetKeyKind(key))
        {
            case KeyKind.Foreign:
                {
                    entry.Key = Remap(entry.Resource);
                    AddFullUrlMapping(entry, entry.Key);
                    return;
                }
            case KeyKind.Temporary:
                {
                    entry.Key = Remap(entry.Resource);
                    AddFullUrlMapping(entry, entry.Key);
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
                        AddFullUrlMapping(entry, entry.Key);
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
    private void InternalizeReferences(Resource resource, Uri entryBase)
    {
        Visitor action = (element, _) =>
        {
            if (element == null) return;

            if (element is ResourceReference reference)
            {
                if (reference.Url != null)
                    reference.Url = new Uri(InternalizeReference(reference.Url.ToString(), entryBase), UriKind.RelativeOrAbsolute);
            }
            else if (element is FhirUri uri)
            {
                uri.Value = InternalizeReference(uri.Value, entryBase);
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

    private IKey GetReplacement(IKey localkey)
    {
          
        IKey replacement = localkey;
        //CCR: To check if this is still needed. Since we don't store the version in the mapper, do we ever need to replace the key multiple times? 
        while (_mapper.Exists(replacement.ResourceId))
        {
            KeyKind triage = (_localhost.GetKeyKind(localkey));
            if (triage == KeyKind.Temporary)
            {
                replacement = _mapper.TryGet(replacement.ResourceId);
            }
            else
            {
                replacement = _mapper.TryGet(replacement.ToString());
            }
        }

        if (replacement != null)
        {
            return replacement;
        }
        else
        {
            throw Error.Create(HttpStatusCode.Conflict, "This reference does not point to a resource in the server or the current transaction: {0}", localkey);
        }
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

        IKey target = _mapper.TryGet(fullUrl);
        if (target == null)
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

    private string InternalizeReference(string uristring, Uri entryBase)
    {
        if (string.IsNullOrWhiteSpace(uristring)) return uristring;

        Uri uri = new Uri(uristring, UriKind.RelativeOrAbsolute);

        // If it is a reference to another contained resource do not internalize.
        // BALLOT: this seems very... ad hoc.
        if (uri.HasFragment()) return uristring;

        if (TryResolveBundleReference(uristring, entryBase, out string resolved)) return resolved;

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
            xdoc.VisitAttributes("img", "src", (n) => n.Value = InternalizeReference(n.Value, entryBase));
            xdoc.VisitAttributes("a", "href", (n) => n.Value = InternalizeReference(n.Value, entryBase));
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
