// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Core.Model;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Model;

[TestFixture]
public class Given_A_Raw_Query_String
{
    [Test]
    public void It_preserves_every_decoded_pair_and_the_first_and_final_spellings_of_each_name()
    {
        var query = ParsedQuery.Parse("?F%6Fo=1&bar=A+B%2BC%26D%253D&FOO=2&foo=3");

        query
            .Pairs.Select(pair => (pair.Key, pair.Value))
            .Should()
            .Equal(("Foo", "1"), ("bar", "A B+C&D%3D"), ("FOO", "2"), ("foo", "3"));
        query.Groups.Select(group => group.Key).Should().Equal("Foo", "bar");
        query.Groups["FOO"].Should().HaveCount(3);
        query.Groups["FOO"].Last().Should().Be(KeyValuePair.Create("foo", "3"));
        query.FinalValues.Keys.Should().Equal("foo", "bar");
        query.FinalValues["FOO"].Should().Be("3");
        query.FinalValues["bar"].Should().Be("A B+C&D%3D");
    }

    [TestCase("")]
    [TestCase("?")]
    public void It_returns_no_parameters_for_an_empty_query(string queryString)
    {
        var query = ParsedQuery.Parse(queryString);

        query.Pairs.Should().BeEmpty();
        query.Groups.Should().BeEmpty();
        query.FinalValues.Should().BeEmpty();
    }

    [Test]
    public void It_skips_empty_segments_and_preserves_repeated_empty_names()
    {
        var query = ParsedQuery.Parse("?&&=first&=last&&");

        query.Pairs.Select(pair => (pair.Key, pair.Value)).Should().Equal(("", "first"), ("", "last"));
        query.Groups.Should().ContainSingle().Which.Key.Should().BeEmpty();
        query.Groups[""].Should().HaveCount(2);
        query.FinalValues[""].Should().Be("last");
    }

    [TestCase("?number=2&NUMBER", "NUMBER")]
    [TestCase("?number=2&number", "number")]
    public void It_assigns_an_empty_value_to_a_bare_final_name(string queryString, string finalSpelling)
    {
        var query = ParsedQuery.Parse(queryString);

        query.Groups["number"].Should().HaveCount(2);
        query.FinalValues.Keys.Should().Equal(finalSpelling);
        query.FinalValues["number"].Should().BeEmpty();
    }

    [Test]
    public void It_splits_at_the_first_literal_equals_before_decoding_either_component()
    {
        var query = ParsedQuery.Parse("?a+b%2B%26%3D=c=d%26e");

        query.Pairs.Select(pair => (pair.Key, pair.Value)).Should().Equal(("a b+&=", "c=d&e"));
    }

    [TestCase("?%zz=1", "%zz", "1")]
    [TestCase("?a=100%", "a", "100%")]
    [TestCase("?a=%FF", "a", "%FF")]
    [TestCase("?a=%C3", "a", "%C3")]
    [TestCase("?a=%u0041", "a", "%u0041")]
    [TestCase("?%C3%A9=x", "é", "x")]
    [TestCase("?a=1;b=2", "a", "1;b=2")]
    [TestCase("a=1", "a", "1")]
    public void It_parses_a_single_query_pair(string queryString, string expectedName, string expectedValue)
    {
        var query = ParsedQuery.Parse(queryString);

        query.Pairs.Select(pair => (pair.Key, pair.Value)).Should().Equal((expectedName, expectedValue));
    }

    [Test]
    public void It_keeps_the_kelvin_sign_lookalike_separate_from_page_token()
    {
        const string lookalike = "pageTo\u212Aen";
        var query = ParsedQuery.Parse($"?pageToken=abc&{lookalike}=xyz");

        query.Groups.Select(group => group.Key).Should().Equal("pageToken", lookalike);
        query.FinalValues["pageToken"].Should().Be("abc");
        query.FinalValues[lookalike].Should().Be("xyz");
    }

    [Test]
    [SetCulture("tr-TR")]
    public void It_recognizes_paging_names_independently_of_the_server_culture()
    {
        var query = ParsedQuery.Parse("?PAGESIZE=5&LIMIT=4");

        query.FinalValues["pageSize"].Should().Be("5");
        query.FinalValues["limit"].Should().Be("4");
    }
}
