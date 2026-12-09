// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using EdFi.DataManagementService.Backend.Composite;
using EdFi.DataManagementService.Backend.External;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit.Composite;

[TestFixture]
public class Given_A_Relational_Composite_Statement_Rewriter
{
    private static RelationalCompositeParameterAllocator CreateAllocator(
        SqlDialect dialect,
        IEnumerable<string>? reservedNames = null
    ) => new(dialect, reservedNames);

    [Test]
    public void It_renames_every_parameter_through_the_allocator_and_rewrites_the_sql()
    {
        var command = new RelationalCommand(
            "SELECT 1 FROM dms.\"Document\" WHERE \"DocumentId\" = @documentId AND \"Uuid\" = @uuid;",
            [new RelationalParameter("@documentId", 42L), new RelationalParameter("@uuid", "u")]
        );

        var rewritten = RelationalCompositeStatementRewriter.Rewrite(
            command,
            CreateAllocator(SqlDialect.Pgsql),
            statementOrdinal: 3
        );

        rewritten.Sql.Should().Contain("@documentId_s3").And.Contain("@uuid_s3");
        rewritten.Sql.Should().NotContain("= @documentId ").And.NotContain("= @uuid;");
        rewritten
            .Parameters.Select(parameter => (parameter.Name, parameter.Value))
            .Should()
            .Equal(("@documentId_s3", (object?)42L), ("@uuid_s3", "u"));
    }

    [Test]
    public void It_preserves_the_provider_configuration_callback()
    {
        Action<DbParameter> configure = _ => { };
        var command = new RelationalCommand(
            "SELECT @ids;",
            [new RelationalParameter("@ids", new[] { Guid.Empty }, configure)]
        );

        var rewritten = RelationalCompositeStatementRewriter.Rewrite(
            command,
            CreateAllocator(SqlDialect.Pgsql),
            0
        );

        rewritten.Parameters.Should().ContainSingle().Which.ConfigureParameter.Should().BeSameAs(configure);
    }

    [Test]
    public void It_substitutes_a_parameter_with_a_raw_expression_and_drops_its_binding()
    {
        var command = new RelationalCommand(
            "SELECT 1 FROM edfi.\"School\" r WHERE r.\"DocumentId\" = @documentId AND r.\"Name\" = @name;",
            [new RelationalParameter("@documentId", 42L), new RelationalParameter("@name", "n")]
        );

        var rewritten = RelationalCompositeStatementRewriter.Rewrite(
            command,
            CreateAllocator(SqlDialect.Pgsql),
            statementOrdinal: 1,
            new Dictionary<string, string> { ["@documentId"] = "@dms_composite_target_documentid" }
        );

        rewritten.Sql.Should().Contain("r.\"DocumentId\" = @dms_composite_target_documentid");
        rewritten.Parameters.Should().ContainSingle().Which.Name.Should().Be("@name_s1");
    }

    [Test]
    public void It_substitutes_a_token_the_command_never_declared_as_a_parameter()
    {
        var command = new RelationalCommand("SELECT 1 WHERE \"DocumentId\" = @documentId;");

        var rewritten = RelationalCompositeStatementRewriter.Rewrite(
            command,
            CreateAllocator(SqlDialect.Pgsql),
            0,
            new Dictionary<string, string>
            {
                ["documentId"] =
                    "NULLIF(current_setting('dms.composite_target_documentid', true), '')::bigint",
            }
        );

        rewritten.Sql.Should().Contain("current_setting");
        rewritten.Parameters.Should().BeEmpty();
    }

    [Test]
    public void It_rejects_a_parameter_token_that_nothing_explains()
    {
        var command = new RelationalCommand(
            "SELECT @known, @unknown;",
            [new RelationalParameter("@known", 1)]
        );

        var act = () =>
            RelationalCompositeStatementRewriter.Rewrite(command, CreateAllocator(SqlDialect.Pgsql), 0);

        act.Should().Throw<InvalidOperationException>().WithMessage("*@unknown*");
    }

    [Test]
    public void It_rejects_a_declared_parameter_the_sql_never_references()
    {
        var command = new RelationalCommand(
            "SELECT @used;",
            [new RelationalParameter("@used", 1), new RelationalParameter("@dangling", 2)]
        );

        var act = () =>
            RelationalCompositeStatementRewriter.Rewrite(command, CreateAllocator(SqlDialect.Pgsql), 0);

        act.Should().Throw<InvalidOperationException>().WithMessage("*@dangling*");
    }

    [Test]
    public void It_does_not_rewrite_sql_server_built_in_variables()
    {
        var command = new RelationalCommand(
            "SELECT @@OPTIONS & 16384, @flag;",
            [new RelationalParameter("@flag", true)]
        );

        var rewritten = RelationalCompositeStatementRewriter.Rewrite(
            command,
            CreateAllocator(SqlDialect.Mssql),
            0
        );

        rewritten.Sql.Should().Contain("@@OPTIONS & 16384");
        rewritten.Sql.Should().Contain("@flag_s0");
    }

    [Test]
    public void It_rewrites_only_executable_postgresql_parameter_tokens()
    {
        var command = new RelationalCommand(
            """
            SELECT '@string', "@quoted_identifier", $$@dollar_string$$, $tag$@tagged_string$tag$, @actual
            -- @line_comment
            /* @block_comment /* @nested_comment */ */;
            """,
            [new RelationalParameter("@actual", 1)]
        );

        var rewritten = RelationalCompositeStatementRewriter.Rewrite(
            command,
            CreateAllocator(SqlDialect.Pgsql),
            4
        );

        rewritten.Sql.Should().Contain("'@string'");
        rewritten.Sql.Should().Contain("\"@quoted_identifier\"");
        rewritten.Sql.Should().Contain("$$@dollar_string$$");
        rewritten.Sql.Should().Contain("$tag$@tagged_string$tag$");
        rewritten.Sql.Should().Contain("-- @line_comment");
        rewritten.Sql.Should().Contain("/* @block_comment /* @nested_comment */ */");
        rewritten.Sql.Should().Contain("@actual_s4");
        rewritten.Parameters.Should().ContainSingle().Which.Name.Should().Be("@actual_s4");
    }

    [Test]
    public void It_rewrites_only_executable_sql_server_parameter_tokens()
    {
        var command = new RelationalCommand(
            """
            SELECT '@string', "@quoted_identifier", [@bracketed]]identifier], @@OPTIONS, @actual
            -- @line_comment
            /* @block_comment */;
            """,
            [new RelationalParameter("@actual", 1)]
        );

        var rewritten = RelationalCompositeStatementRewriter.Rewrite(
            command,
            CreateAllocator(SqlDialect.Mssql),
            5
        );

        rewritten.Sql.Should().Contain("'@string'");
        rewritten.Sql.Should().Contain("\"@quoted_identifier\"");
        rewritten.Sql.Should().Contain("[@bracketed]]identifier]");
        rewritten.Sql.Should().Contain("@@OPTIONS");
        rewritten.Sql.Should().Contain("-- @line_comment");
        rewritten.Sql.Should().Contain("/* @block_comment */");
        rewritten.Sql.Should().Contain("@actual_s5");
        rewritten.Parameters.Should().ContainSingle().Which.Name.Should().Be("@actual_s5");
    }

    [Test]
    public void It_reads_a_postgresql_escape_string_through_a_backslash_escaped_quote()
    {
        // Read with only doubled-quote escapes, the first literal closes at "\'", the next quote opens a
        // literal that runs into the second statement, and @second is never seen.
        var command = new RelationalCommand(
            @"SELECT @first WHERE length(E'a\'b') > 0; SELECT @second WHERE length(e'a\'b') > 0;",
            [new RelationalParameter("@first", 1), new RelationalParameter("@second", 2)]
        );

        var rewritten = RelationalCompositeStatementRewriter.Rewrite(
            command,
            CreateAllocator(SqlDialect.Pgsql),
            0
        );

        rewritten
            .Sql.Should()
            .Be(@"SELECT @first_s0 WHERE length(E'a\'b') > 0; SELECT @second_s0 WHERE length(e'a\'b') > 0;");
        rewritten
            .Parameters.Select(static parameter => parameter.Name)
            .Should()
            .Equal("@first_s0", "@second_s0");
    }

    [Test]
    public void It_reads_a_postgresql_name_ending_in_e_before_a_quote_as_an_ordinary_literal()
    {
        // "LIKE'" does not open an escape string: the "E" ends a longer name, so 'a\' is complete.
        var command = new RelationalCommand(
            @"SELECT 1 WHERE ""Code"" LIKE'a\' AND @actual = 1;",
            [new RelationalParameter("@actual", 1)]
        );

        var rewritten = RelationalCompositeStatementRewriter.Rewrite(
            command,
            CreateAllocator(SqlDialect.Pgsql),
            0
        );

        rewritten.Sql.Should().Be(@"SELECT 1 WHERE ""Code"" LIKE'a\' AND @actual_s0 = 1;");
    }

    [Test]
    public void It_reads_a_postgresql_escape_string_continued_on_the_next_line()
    {
        // PostgreSQL joins string segments separated by whitespace that holds a newline, and line comments
        // may sit between them. A segment continuing an escape string is part of it, so "\'" stays inside
        // the literal. Read as an ordinary literal, the segment closes at "\'" and its last quote opens a
        // literal that hides the marker after it. The second statement puts line comments between the
        // segments.
        const string Sql =
            "SELECT length(E'a'\n  'b\\'c') > @first; "
            + "SELECT length(e'a' -- note\n-- another note\n\t'b\\'c') > @second;";
        var command = new RelationalCommand(
            Sql,
            [new RelationalParameter("@first", 1), new RelationalParameter("@second", 2)]
        );

        var rewritten = RelationalCompositeStatementRewriter.Rewrite(
            command,
            CreateAllocator(SqlDialect.Pgsql),
            0
        );

        rewritten.Sql.Should().Be(Sql.Replace("@first", "@first_s0").Replace("@second", "@second_s0"));
        rewritten
            .Parameters.Select(static parameter => parameter.Name)
            .Should()
            .Equal("@first_s0", "@second_s0");
    }

    [TestCase("\v\n", TestName = "vertical tab before the newline")]
    [TestCase("\n\v", TestName = "vertical tab after the newline")]
    [TestCase("\v\r\n\v", TestName = "vertical tabs around a CRLF")]
    public void It_reads_a_postgresql_escape_string_continued_across_vertical_tabs(string separator)
    {
        // PostgreSQL counts a vertical tab as whitespace on either side of the newline that joins the
        // segments. Ending the escape string at the vertical tab would read the continuation as an ordinary
        // literal and hide @first.
        var sql = $"SELECT length(E'a'{separator}'b\\'c') > @first;";
        var command = new RelationalCommand(sql, [new RelationalParameter("@first", 1)]);

        var rewritten = RelationalCompositeStatementRewriter.Rewrite(
            command,
            CreateAllocator(SqlDialect.Pgsql),
            0
        );

        rewritten.Sql.Should().Be(sql.Replace("@first", "@first_s0"));
    }

    [Test]
    public void It_reads_a_postgresql_ordinary_literal_continued_on_the_next_line_without_escapes()
    {
        // Only an escape string's continuation reads backslash escapes: 'b\' continuing an ordinary
        // literal is complete, so @actual is executable.
        var command = new RelationalCommand(
            "SELECT 'a'\n'b\\', @actual;",
            [new RelationalParameter("@actual", 1)]
        );

        var rewritten = RelationalCompositeStatementRewriter.Rewrite(
            command,
            CreateAllocator(SqlDialect.Pgsql),
            0
        );

        rewritten.Sql.Should().Be("SELECT 'a'\n'b\\', @actual_s0;");
    }

    [TestCase("SELECT E'a' || 'b\\', @actual;", TestName = "operator between the literals")]
    [TestCase("SELECT E'a'\v'b\\', @actual;", TestName = "vertical tab without a newline")]
    public void It_reads_a_postgresql_escape_string_followed_on_the_same_line_as_ended(string sql)
    {
        // Without a CR or LF between them, a quote after an escape string continues nothing, even when only
        // a vertical tab separates them: 'b\' is a separate ordinary literal, so @actual is executable.
        var command = new RelationalCommand(sql, [new RelationalParameter("@actual", 1)]);

        var rewritten = RelationalCompositeStatementRewriter.Rewrite(
            command,
            CreateAllocator(SqlDialect.Pgsql),
            0
        );

        rewritten.Sql.Should().Be(sql.Replace("@actual", "@actual_s0"));
    }

    [TestCase(@"SELECT e'a\', @actual;")]
    [TestCase("SELECT e'a'\n'b\\', @actual;")]
    public void It_reads_no_escape_strings_in_sql_server_statements(string sql)
    {
        // SQL Server has no escape strings: "e'a\'" is a name followed by the complete literal 'a\', so
        // @actual is executable, and a literal on the next line continues nothing. Read as a PostgreSQL
        // escape string, or its continuation, the literal would hide @actual.
        var command = new RelationalCommand(sql, [new RelationalParameter("@actual", 1)]);

        var rewritten = RelationalCompositeStatementRewriter.Rewrite(
            command,
            CreateAllocator(SqlDialect.Mssql),
            0
        );

        rewritten.Sql.Should().Be(sql.Replace("@actual", "@actual_s0"));
    }

    [Test]
    public void It_rewrites_whole_tokens_so_a_prefix_name_cannot_corrupt_a_longer_one()
    {
        var command = new RelationalCommand(
            "SELECT @p1, @p10;",
            [new RelationalParameter("@p1", 1), new RelationalParameter("@p10", 10)]
        );

        var rewritten = RelationalCompositeStatementRewriter.Rewrite(
            command,
            CreateAllocator(SqlDialect.Pgsql),
            2
        );

        rewritten.Sql.Should().Be("SELECT @p1_s2, @p10_s2;");
    }

    [Test]
    public void It_keeps_the_allocator_names_unique_across_statements()
    {
        var allocator = CreateAllocator(SqlDialect.Pgsql);
        var command = new RelationalCommand(
            "SELECT @documentId;",
            [new RelationalParameter("@documentId", 1L)]
        );

        var first = RelationalCompositeStatementRewriter.Rewrite(command, allocator, 0);
        var second = RelationalCompositeStatementRewriter.Rewrite(command, allocator, 1);

        first.Parameters[0].Name.Should().Be("@documentId_s0");
        second.Parameters[0].Name.Should().Be("@documentId_s1");
    }
}
