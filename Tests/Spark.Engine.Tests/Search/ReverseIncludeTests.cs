/*
 * Copyright (c) 2016-2018, Firely <info@fire.ly>
 * Copyright (c) 2021-2025, Incendi <info@incendi.no>
 *
 * SPDX-License-Identifier: BSD-3-Clause
 */

using Xunit;
using Spark.Engine.Search.Model;
using System;

namespace Spark.Engine.Tests.Search;

public class ReverseIncludeTests
{
    [Fact]
    public void TestParseValid()
    {
        ReverseInclude sut = ReverseInclude.Parse("Patient:actor");

        Assert.Equal("Patient", sut.ResourceType);
        Assert.Equal("actor", sut.SearchPath);
    }
    [Fact]
    public void TestParseValidLongerPath()
    {
        ReverseInclude sut = ReverseInclude.Parse("Provenance:target.patient");

        Assert.Equal("Provenance", sut.ResourceType);
        Assert.Equal("target.patient", sut.SearchPath);
    }

    /// <summary>
    /// R5 defines the directive as up to three colon-separated components:
    /// "[_include|_revinclude]=[resource]:[parameter]:[targetType]", where [targetType] is "a specific resource
    /// type (for when a search parameter refers to references of multiple types)"
    /// (https://hl7.org/fhir/search.html#revinclude). The colons separate the components, so the resource type
    /// must stop at the first one - the third component must not be swallowed into it.
    /// </summary>
    [Fact]
    public void TestParseWithTargetType()
    {
        ReverseInclude sut = ReverseInclude.Parse("Provenance:target:Medication");

        Assert.Equal("Provenance", sut.ResourceType);
        Assert.Equal("target", sut.SearchPath);
        Assert.Equal("Medication", sut.TargetType);
    }

    [Fact]
    public void TestParseWithoutTargetTypeLeavesItNull()
    {
        ReverseInclude sut = ReverseInclude.Parse("Patient:actor");

        Assert.Null(sut.TargetType);
    }

    [Fact]
    public void TestParseChainedSearchPathWithTargetType()
    {
        ReverseInclude sut = ReverseInclude.Parse("Provenance:target.patient:Patient");

        Assert.Equal("Provenance", sut.ResourceType);
        Assert.Equal("target.patient", sut.SearchPath);
        Assert.Equal("Patient", sut.TargetType);
    }

    [Fact]
    public void TestParseTooManyComponents()
    {
        Assert.Throws<ArgumentException>(() => _ = ReverseInclude.Parse("Provenance:target:Patient:extra"));
    }

    [Fact]
    public void TestParseEmptyTargetType()
    {
        Assert.Throws<ArgumentException>(() => _ = ReverseInclude.Parse("Provenance:target:"));
    }

    [Fact]
    public void TestParseNull()
    {
        Assert.Throws<ArgumentNullException>(() => _ = ReverseInclude.Parse(null));
    }

    [Fact]
    public void TestParseInvalid()
    {
        Assert.Throws<ArgumentException>(() => _ = ReverseInclude.Parse("bla;foo"));
    }
}
