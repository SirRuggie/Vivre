using System.Management.Automation.Language;

namespace Vivre.Core.PowerShell;

/// <summary>
/// Embeds a value in generated PowerShell as a single-quoted string literal. PowerShell treats the
/// typographic quotes U+2018–U+201B (‘ ’ ‚ ‛, common in names pasted from Word or Outlook) as single
/// quotes too, so doubling only the ASCII <c>'</c> lets such a value end the literal early: the script
/// breaks, or a crafted name injects commands. PowerShell's own escaper doubles every single-quote form.
/// Use this for every value placed inside generated script text; prefer AddParameter where a script can
/// take parameters.
/// </summary>
public static class PsLiteral
{
    /// <summary>The escaped content to place between existing single quotes in a script template.</summary>
    public static string Escape(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return CodeGeneration.EscapeSingleQuotedStringContent(value);
    }

    /// <summary>The complete single-quoted literal, quotes included.</summary>
    public static string Quote(string value) => "'" + Escape(value) + "'";
}
