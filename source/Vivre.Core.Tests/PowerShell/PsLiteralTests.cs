using System.Management.Automation.Language;
using Vivre.Core.PowerShell;
using Xunit;

namespace Vivre.Core.Tests.PowerShell;

public class PsLiteralTests
{
    [Theory]
    [InlineData("Tool")]
    [InlineData(@"C:\Windows\Temp\VivrePackages\Tool")]
    [InlineData("O'Brien")]
    [InlineData("Tool\u2019s Setup")]                       // ’ right single quote (Word/Outlook apostrophe)
    [InlineData("\u2018quoted\u2019")]                       // ‘ ’
    [InlineData("a\u201Ab\u201Bc")]                          // ‚ ‛
    [InlineData("Tool\u2019; Remove-Item C:\\x; \u2019")]   // injection attempt
    public void Quoted_value_parses_back_as_one_literal_with_the_same_text(string value)
    {
        string script = "$x = " + PsLiteral.Quote(value);

        ScriptBlockAst ast = Parser.ParseInput(script, out _, out ParseError[] errors);

        Assert.Empty(errors);
        StatementAst statement = Assert.Single(ast.EndBlock.Statements);
        var assignment = Assert.IsType<AssignmentStatementAst>(statement);
        var expression = Assert.IsType<CommandExpressionAst>(assignment.Right);
        var constant = Assert.IsType<StringConstantExpressionAst>(expression.Expression);
        Assert.Equal(value, constant.Value);
    }

    [Fact]
    public void Ordinary_names_are_unchanged_from_the_old_escaper()
    {
        foreach (string value in new[] { "Tool", "O'Brien", @"D:\pkgs\App 1.2" })
        {
            Assert.Equal("'" + value.Replace("'", "''") + "'", PsLiteral.Quote(value));
        }
    }

    [Fact]
    public void Old_escaper_was_injectable_with_a_curly_quote()
    {
        // Documents the defect this type fixes: the old ASCII-only escaping lets ’ end the literal.
        string old = "'" + "x\u2019; Get-Date; \u2019".Replace("'", "''") + "'";
        ScriptBlockAst ast = Parser.ParseInput("$x = " + old, out _, out _);
        Assert.True(ast.EndBlock.Statements.Count > 1);
    }
}
