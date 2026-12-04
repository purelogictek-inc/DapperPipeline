using System.Text;
using System.Text.RegularExpressions;
using DapperPipeline.Abstractions;

namespace DapperPipeline.Dialects.PostgreSql;

/// <summary>
/// Parameter scanner for PostgreSQL via Npgsql named parameter mode (<c>@Word</c> style).
/// No DECLARE detection — PostgreSQL has no table variables; use CTEs instead.
/// </summary>
internal sealed partial class PostgreSqlParameterScanner : IParameterScanner
{
    // Npgsql supports @Word named parameters as a convenience mapping.
    // No DECLARE @Var TABLE equivalent exists in PostgreSQL.
    private static readonly Regex TokenPattern = MyRegex();

    // Skipped, in order: quoted string, line comment, block comment, dollar-quoted string
    // ($$...$$ or $tag$...$tag$), and the @@ operator. What is left is group 1, a parameter.
    [GeneratedRegex(
        @"'[^']*'|--[^\r\n]*|/\*.*?\*/|(?<![\w$])\$(?<tag>[A-Za-z_]\w*|)\$.*?\$\k<tag>\$|@@|(@\w+)",
        RegexOptions.Compiled | RegexOptions.Singleline)]
    private static partial Regex MyRegex();

    /// <inheritdoc />
    public string Process(string sql, int scopeIndex, ISet<string> scopedParams)
    {
        if (string.IsNullOrEmpty(sql)) return sql;

        var sb = new StringBuilder(sql.Length);
        var lastIndex = 0;

        foreach (Match match in TokenPattern.Matches(sql))
        {
            sb.Append(sql, lastIndex, match.Index - lastIndex);
            lastIndex = match.Index + match.Length;

            if (!match.Groups[1].Success)
            {
                sb.Append(match.Value);
                continue;
            }

            var paramToken = match.Groups[1].Value; // e.g. "@BranchId"
            var paramName = paramToken[1..]; // e.g. "BranchId"

            if (scopedParams.Contains(paramName))
                sb.Append($"@p{scopeIndex:D3}_{paramName}");
            else
                throw new InvalidOperationException(
                    $"Unknown parameter '{paramToken}' in SQL literal. " +
                    $"Pass the value through an interpolation hole instead (e.g. Append($\"... = {{value}}\")). " +
                    $"Raw @Word references in literal SQL are only valid for DECLARE'd variables.");
        }

        sb.Append(sql, lastIndex, sql.Length - lastIndex);
        return sb.ToString();
    }
}