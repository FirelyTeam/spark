/*
 * Copyright (c) 2026, Incendi <info@incendi.no>
 *
 * SPDX-License-Identifier: BSD-3-Clause
 */

using System;
using System.Text.RegularExpressions;

namespace Spark.Engine.Service;

/// <summary>
/// Helpers for resolving references inside a Bundle against <c>Bundle.entry.fullUrl</c>,
/// following https://hl7.org/fhir/R4/bundle.html#references.
/// </summary>
internal static class BundleFullUrl
{
    private const string TypeAndId = @"(?<type>[A-Z][A-Za-z]+)/(?<id>[A-Za-z0-9\-\.]{1,64})(/_history/(?<vid>[A-Za-z0-9\-\.]{1,64}))?";

    private static readonly Regex AbsoluteRestfulUrl = new($@"^(?<base>https?://.+?)/{TypeAndId}$", RegexOptions.Compiled);
    private static readonly Regex RelativeRestfulUrl = new($"^{TypeAndId}$", RegexOptions.Compiled);
    // RFC 3986 scheme; required so a path such as "/Patient/1" is not taken for a file URI on Unix.
    private static readonly Regex Scheme = new(@"^[A-Za-z][A-Za-z0-9+\-.]*:", RegexOptions.Compiled);

    /// <summary>
    /// Returns whether <paramref name="fullUrl"/> is an absolute URI, as <c>Bundle.entry.fullUrl</c> must be
    /// (https://hl7.org/fhir/R4/bundle-definitions.html#Bundle.entry.fullUrl).
    /// </summary>
    public static bool IsAbsoluteUri(string fullUrl)
    {
        return fullUrl != null && Scheme.IsMatch(fullUrl) && Uri.TryCreate(fullUrl, UriKind.Absolute, out _);
    }

    /// <summary>
    /// Normalizes an absolute <c>fullUrl</c> or reference so equal targets compare equal:
    /// <c>urn:uuid:</c>/<c>urn:oid:</c> are kept as is; http(s) URLs get a lowercase scheme and host,
    /// no trailing slash and no <c>_history</c> segment.
    /// </summary>
    /// <param name="value">An absolute URI.</param>
    /// <param name="versionId">The version from a <c>_history</c> segment, if any.</param>
    /// <returns>The normalized form, or <c>null</c> when <paramref name="value"/> cannot identify a bundle entry.</returns>
    public static string Normalize(string value, out string versionId)
    {
        versionId = null;
        if (string.IsNullOrWhiteSpace(value))
            return null;

        if (value.StartsWith("urn:uuid:", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("urn:oid:", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            return null;
        }

        string normalized = uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/');

        Match match = AbsoluteRestfulUrl.Match(normalized);
        if (match.Success && match.Groups["vid"].Success)
        {
            versionId = match.Groups["vid"].Value;
            return $"{match.Groups["base"].Value}/{match.Groups["type"].Value}/{match.Groups["id"].Value}";
        }

        return normalized;
    }

    /// <summary>
    /// Returns the service base of a RESTful <c>fullUrl</c> (e.g. <c>http://example.org/fhir</c> for
    /// <c>http://example.org/fhir/Patient/1</c>), or <c>null</c> when it is not a RESTful URL.
    /// </summary>
    public static Uri GetRestfulBase(string fullUrl)
    {
        if (string.IsNullOrWhiteSpace(fullUrl))
            return null;

        Match match = AbsoluteRestfulUrl.Match(fullUrl);
        return match.Success && Uri.TryCreate(match.Groups["base"].Value, UriKind.Absolute, out Uri baseUri)
            ? baseUri
            : null;
    }

    /// <summary>
    /// Makes a reference absolute: absolute references are returned as is, relative
    /// <c>Type/id[/_history/vid]</c> references are resolved against <paramref name="baseUri"/>.
    /// </summary>
    /// <returns>The absolute reference, or <c>null</c> when it cannot refer to a bundle entry.</returns>
    public static string ToAbsolute(string reference, Uri baseUri)
    {
        if (string.IsNullOrWhiteSpace(reference))
            return null;

        if (reference.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || reference.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || reference.StartsWith("urn:", StringComparison.OrdinalIgnoreCase))
        {
            return reference;
        }

        if (baseUri == null || !RelativeRestfulUrl.IsMatch(reference))
            return null;

        return $"{baseUri.ToString().TrimEnd('/')}/{reference}";
    }
}
