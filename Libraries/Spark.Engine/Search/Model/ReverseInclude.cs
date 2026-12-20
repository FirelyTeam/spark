/*
 * Copyright (c) 2016-2018, Firely <info@fire.ly>
 * Copyright (c) 2021-2025, Incendi <info@incendi.no>
 *
 * SPDX-License-Identifier: BSD-3-Clause
 */

using System;
using System.Linq;

namespace Spark.Engine.Search.Model;

public class ReverseInclude
{
    public string ResourceType { get; set; }
    public string SearchPath { get; set; }
    public string TargetType { get; set; }

    /// <summary>
    /// Per https://hl7.org/fhir/search.html#revinclude, a directive has the format
    /// "[resource]:[parameter]:[targetType]", where [parameter] may be a dotted chain of
    /// search parameters and the targetType is optional. Colons only separate the components,
    /// so the split is on colons with at most three segments.
    /// </summary>
    /// <param name="reverseInclude"></param>
    /// <returns>ReverseInclude instance with ResourceType, the chained SearchPath, and the optional TargetType.</returns>
    public static ReverseInclude Parse(string reverseInclude)
    {
        ArgumentNullException.ThrowIfNull(reverseInclude);

        string[] parts = reverseInclude.Split(':');
        if (parts.Length is < 2 or > 3 || parts.Any(string.IsNullOrEmpty))
        {
            throw new ArgumentException(string.Format("reverseInclude '{0}' does not adhere to the format 'ResourceType.searchParameter[.searchParameter][:targetType]'", reverseInclude));
        }

        return new ReverseInclude
        {
            ResourceType = parts[0],
            SearchPath = parts[1],
            TargetType = parts.Length == 3 ? parts[2] : null,
        };
    }
}
