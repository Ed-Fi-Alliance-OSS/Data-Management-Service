// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Ddl.Tests.Unit;

/// <summary>
/// The join order inside the people auth views is part of their contract: the SQL Server single-record check
/// runs with <c>FORCE ORDER</c>, so reordering the joins changes no result but makes every check read all the
/// people below the caller's claims.
/// </summary>
[TestFixtureSource(nameof(Kinds))]
public class Given_A_People_Auth_View_Definition(AuthPeopleViewKind kind)
{
    private static readonly AuthPeopleViewKind[] Kinds = Enum.GetValues<AuthPeopleViewKind>();

    private AuthPeopleAuthViewDefinition _definition = default!;

    [SetUp]
    public void Setup()
    {
        _definition = AuthObjectDefinitions.GetPeopleAuthViewDefinition(kind);
    }

    [Test]
    public void It_should_start_every_arm_at_the_table_that_holds_the_person()
    {
        foreach (var arm in _definition.ViewDefinition.Arms)
        {
            var person = arm.OutputColumns.Single(column =>
                column.Column == _definition.PersonDocumentIdOutputColumn
            );

            arm.SourceAlias.Should().Be(person.Alias);
        }
    }

    [Test]
    public void It_should_end_every_arm_at_the_education_organization_hierarchy()
    {
        foreach (var arm in _definition.ViewDefinition.Arms)
        {
            arm.Joins[^1].Table.Should().Be(AuthNames.EdOrgIdToEdOrgId);
        }
    }

    [Test]
    public void It_should_join_every_table_to_the_one_before_it()
    {
        foreach (var arm in _definition.ViewDefinition.Arms)
        {
            var previousAlias = arm.SourceAlias;

            foreach (var join in arm.Joins)
            {
                join.On.Should()
                    .OnlyContain(on => on.LeftAlias == previousAlias && on.RightAlias == join.Alias);
                previousAlias = join.Alias;
            }
        }
    }
}
