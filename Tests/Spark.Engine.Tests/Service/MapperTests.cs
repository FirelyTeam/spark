/*
 * Copyright (c) 2026, Incendi <info@incendi.no>
 *
 * SPDX-License-Identifier: BSD-3-Clause
 */

using System;
using Spark.Engine.Service;
using Xunit;

namespace Spark.Engine.Tests.Service;

public class MapperTests
{
    [Fact]
    public void TryGet_UnknownKey_ReturnsDefault()
    {
        var mapper = new Mapper<string, string>();

        Assert.Null(mapper.TryGet("a"));
        Assert.False(mapper.Exists("a"));
    }

    [Fact]
    public void Remap_NewKey_AddsMapping()
    {
        var mapper = new Mapper<string, string>();

        Assert.Equal("1", mapper.Remap("a", "1"));

        Assert.True(mapper.Exists("a"));
        Assert.Equal("1", mapper.TryGet("a"));
    }

    [Fact]
    public void Remap_ExistingKey_ReplacesMapping()
    {
        var mapper = new Mapper<string, string>();
        mapper.Remap("a", "1");

        mapper.Remap("a", "2");

        Assert.Equal("2", mapper.TryGet("a"));
    }

    [Fact]
    public void Clear_RemovesAllMappings()
    {
        var mapper = new Mapper<string, string>();
        mapper.Remap("a", "1");

        mapper.Clear();

        Assert.False(mapper.Exists("a"));
    }

    [Fact]
    public void Merge_AddsMissingAndKeepsEqualMappings()
    {
        var mapper = new Mapper<string, string>();
        mapper.Remap("a", "1");
        var other = new Mapper<string, string>();
        other.Remap("a", "1");
        other.Remap("b", "2");

        mapper.Merge(other);

        Assert.Equal("1", mapper.TryGet("a"));
        Assert.Equal("2", mapper.TryGet("b"));
    }

    [Fact]
    public void Merge_ConflictingMapping_Throws()
    {
        var mapper = new Mapper<string, string>();
        mapper.Remap("a", "1");
        var other = new Mapper<string, string>();
        other.Remap("a", "2");

        Assert.Throws<InvalidOperationException>(() => mapper.Merge(other));
        Assert.Equal("1", mapper.TryGet("a"));
    }
}
