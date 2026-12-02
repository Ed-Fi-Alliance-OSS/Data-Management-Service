// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

// Shares the descriptor write harness of the precondition tests.
public partial class Given_Descriptor_Write_Preconditions
{
    /// <summary>
    /// The descriptor INSERT and UPDATE declare every <c>dms.Descriptor</c> field on SQL Server from its
    /// column, so a short value, a long value and a null declare the same type. PostgreSQL binds as before.
    /// </summary>
    [TestFixture]
    [Parallelizable]
    public class Given_Descriptor_Write_Field_Parameter_Declarations
    {
        private static readonly DocumentUuid _documentUuid = new(
            Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb")
        );

        private static JsonObject Body(
            string codeValue = "Charter",
            string? shortDescription = "Charter",
            string? description = "Charter",
            string? effectiveBeginDate = "2024-01-01",
            string? effectiveEndDate = null
        )
        {
            JsonObject body = new()
            {
                ["namespace"] = "uri://ed-fi.org/SchoolTypeDescriptor",
                ["codeValue"] = codeValue,
            };
            AddIfPresent(body, "shortDescription", shortDescription);
            AddIfPresent(body, "description", description);
            AddIfPresent(body, "effectiveBeginDate", effectiveBeginDate);
            AddIfPresent(body, "effectiveEndDate", effectiveEndDate);
            return body;

            static void AddIfPresent(JsonObject body, string name, string? value)
            {
                if (value is not null)
                {
                    body[name] = value;
                }
            }
        }

        private static async Task<RelationalCommand> CaptureInsertAsync(SqlDialect dialect, JsonObject body)
        {
            var sessionFactory = new RecordingRelationalWriteSessionFactory(dialect);
            sessionFactory.Session.Executor.ResultSets.Enqueue([CreateContentVersionRow(42L)]);
            var sut = CreateSut(
                new StubRelationalWriteTargetLookupService
                {
                    PostResult = new RelationalWriteTargetLookupResult.CreateNew(_documentUuid),
                },
                sessionFactory
            );

            var result = await sut.HandlePostWithSamePolicyForCreateAndUpdateAsync(
                new DescriptorWriteRequest(
                    CreateMappingSet(dialect),
                    _descriptorResource,
                    body,
                    _documentUuid,
                    new TraceId("descriptor-insert-declarations")
                )
            );

            result.Should().BeOfType<UpsertResult.InsertSuccess>();
            return sessionFactory.Session.Executor.Commands.Single(command =>
                command.CommandText.Contains("INSERT INTO", StringComparison.Ordinal)
            );
        }

        private static async Task<RelationalCommand> CaptureUpdateAsync(SqlDialect dialect, JsonObject body)
        {
            var sessionFactory = new RecordingRelationalWriteSessionFactory(dialect);
            sessionFactory.Session.ScalarResults.Enqueue(44L);
            sessionFactory.Session.Executor.ResultSets.Enqueue([
                CreatePersistedDescriptorRow(description: "Previous"),
            ]);
            sessionFactory.Session.Executor.ResultSets.Enqueue([CreateContentVersionRow(45L)]);
            var sut = CreateSut(
                new StubRelationalWriteTargetLookupService
                {
                    PutResult = new RelationalWriteTargetLookupResult.ExistingDocument(
                        345L,
                        _documentUuid,
                        44L
                    ),
                },
                sessionFactory
            );

            var result = await sut.HandlePutAsync(
                new DescriptorWriteRequest(
                    CreateMappingSet(dialect),
                    _descriptorResource,
                    body,
                    _documentUuid,
                    new TraceId("descriptor-update-declarations")
                )
            );

            result.Should().BeOfType<UpdateResult.UpdateSuccess>();
            return sessionFactory.Session.Executor.Commands.Single(command =>
                command.CommandText.Contains("UPDATE", StringComparison.Ordinal)
                && command.CommandText.Contains("Descriptor", StringComparison.Ordinal)
            );
        }

        private static Task<RelationalCommand> CaptureAsync(
            bool insert,
            SqlDialect dialect,
            JsonObject body
        ) => insert ? CaptureInsertAsync(dialect, body) : CaptureUpdateAsync(dialect, body);

        [TestCase(true)]
        [TestCase(false)]
        public async Task It_declares_every_field_from_its_column_whatever_the_values(bool insert)
        {
            var shortValues = MssqlParameterDeclarationTestSupport.Declarations(
                await CaptureAsync(insert, SqlDialect.Mssql, Body(shortDescription: "C", description: "C"))
            );
            var longValues = MssqlParameterDeclarationTestSupport.Declarations(
                await CaptureAsync(
                    insert,
                    SqlDialect.Mssql,
                    Body(
                        shortDescription: new string('s', 75),
                        description: new string('d', 1024),
                        effectiveEndDate: "2030-06-30"
                    )
                )
            );
            var nullValues = MssqlParameterDeclarationTestSupport.Declarations(
                await CaptureAsync(
                    insert,
                    SqlDialect.Mssql,
                    Body(shortDescription: null, description: null, effectiveBeginDate: null)
                )
            );

            longValues.Should().Equal(shortValues);
            nullValues.Should().Equal(shortValues);
            shortValues["@namespace"].Should().Be((SqlDbType.NVarChar, 255, (byte)0, (byte)0));
            shortValues["@codeValue"].Should().Be((SqlDbType.NVarChar, 50, (byte)0, (byte)0));
            shortValues["@shortDescription"].Should().Be((SqlDbType.NVarChar, 75, (byte)0, (byte)0));
            shortValues["@description"].Should().Be((SqlDbType.NVarChar, 1024, (byte)0, (byte)0));
            shortValues["@effectiveBeginDate"].Should().Be((SqlDbType.Date, 0, (byte)0, (byte)0));
            shortValues["@effectiveEndDate"].Should().Be((SqlDbType.Date, 0, (byte)0, (byte)0));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task It_binds_the_effective_dates_as_date_values_on_sql_server(bool insert)
        {
            var command = await CaptureAsync(insert, SqlDialect.Mssql, Body(effectiveEndDate: "2030-06-30"));

            Value(command, "@effectiveBeginDate").Should().Be(new DateOnly(2024, 1, 1));
            Value(command, "@effectiveEndDate").Should().Be(new DateOnly(2030, 6, 30));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task It_binds_the_effective_dates_as_text_on_postgresql(bool insert)
        {
            var command = await CaptureAsync(insert, SqlDialect.Pgsql, Body(effectiveEndDate: null));

            Value(command, "@effectiveBeginDate").Should().Be("2024-01-01");
            Value(command, "@effectiveEndDate").Should().BeNull();
            command
                .Parameters.Single(parameter => parameter.Name == "@effectiveBeginDate")
                .ConfigureParameter.Should()
                .BeNull();
            command.CommandText.Should().Contain("@effectiveBeginDate::date");
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task It_leaves_postgresql_string_fields_as_npgsql_infers_them(bool insert)
        {
            var command = await CaptureAsync(insert, SqlDialect.Pgsql, Body());

            foreach (var name in new[] { "@namespace", "@codeValue", "@shortDescription", "@description" })
            {
                var parameter = command.Parameters.Single(parameter => parameter.Name == name);
                MssqlParameterDeclarationTestSupport
                    .DescribeNpgsql(parameter)
                    .Should()
                    .Be(MssqlParameterDeclarationTestSupport.DescribeNpgsql(parameter, configure: false));
            }
        }

        [Test]
        public async Task It_refuses_a_code_value_wider_than_its_column_before_execution()
        {
            // 26 supplementary characters: within a 50-character maxLength, but 52 UTF-16 code units.
            var command = await CaptureInsertAsync(
                SqlDialect.Mssql,
                Body(codeValue: string.Concat(Enumerable.Repeat("\U0001F600", 26)))
            );

            var bind = () =>
                MssqlParameterDeclarationTestSupport.BindSql(
                    command.Parameters.Single(parameter => parameter.Name == "@codeValue")
                );

            bind.Should()
                .Throw<InvalidOperationException>()
                .WithMessage("*'@codeValue'*52 UTF-16 code units*declared length of 50*");
        }

        [Test]
        public async Task It_keeps_the_ownership_token_typed_as_int16()
        {
            var command = await CaptureInsertAsync(SqlDialect.Mssql, Body());

            MssqlParameterDeclarationTestSupport
                .BindSql(
                    command.Parameters.Single(parameter => parameter.Name == "@createdByOwnershipTokenId")
                )
                .DbType.Should()
                .Be(DbType.Int16);
        }

        private static object? Value(RelationalCommand command, string name) =>
            command.Parameters.Single(parameter => parameter.Name == name).Value;
    }
}
