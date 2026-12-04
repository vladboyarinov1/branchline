using System.Collections.Frozen;
using System.IO;

namespace Branchline.Windows;

internal enum DiffLanguage { Plain, JavaScript, Jsx, CSharp, CLike, Swift, Python, Shell, PowerShell, Css, Json, Markup, Yaml, Sql }
internal enum CodeInk { Keyword, String, Number, Comment, Type, Property, Tag }
internal readonly record struct CodeRange(int Start, int Length, CodeInk Ink);

internal static class DiffHighlight
{
    internal const int MaxLineLength = 2048;
    internal const int MaxTokens = 128;

    private static readonly FrozenSet<string> Empty = Words("");
    private static readonly FrozenSet<string> JavaScript = Words(
        "as async await break case catch class const continue debugger declare default delete do else enum export extends false finally for from " +
        "function get if implements import in infer instanceof interface keyof let module namespace new null of private protected public readonly " +
        "return satisfies set static super switch this throw true try type typeof undefined var void while with yield");
    private static readonly FrozenSet<string> CSharp = Words(
        "abstract as async await base break case catch checked class const continue default delegate do else enum event explicit extern false " +
        "file finally fixed for foreach from get global goto if implicit in init interface internal is join let lock namespace new null object " +
        "operator out override params partial private protected public readonly record ref required return sealed select set sizeof stackalloc " +
        "static struct switch this throw true try typeof unchecked unsafe using value var virtual void volatile where while with yield");
    private static readonly FrozenSet<string> CLike = Words(
        "abstract as assert async await break case catch class const constexpr continue default defer do else enum export extends extern false " +
        "final fn for foreach func goto if impl implements import in interface let match mod move mut namespace new nil nullptr null override " +
        "package private protected pub public ref return self sizeof static struct super switch this throw trait true try typedef typename union " +
        "unsafe unsigned use using var virtual void volatile where while yield");
    private static readonly FrozenSet<string> Swift = Words(
        "actor any as associatedtype async await break case catch class consuming continue convenience copy default defer deinit didSet do else enum " +
        "extension false fileprivate final for func get guard if import in indirect init inout internal is isolated lazy let mutating nonisolated " +
        "nil open operator override package private protocol public repeat required rethrows return self Self sending set some static struct super " +
        "switch throw throws true try typealias unowned var weak where while willSet");
    private static readonly FrozenSet<string> Python = Words(
        "and as assert async await break case class continue def del elif else except False finally for from global if import in is lambda match " +
        "None nonlocal not or pass raise return True try while with yield");
    private static readonly FrozenSet<string> Shell = Words(
        "case do done elif else esac export fi for function if in local readonly return select set then time trap typeset until unset while");
    private static readonly FrozenSet<string> PowerShell = Words(
        "begin break catch class continue data do dynamicparam else elseif end enum exit filter finally for foreach from function if in param " +
        "process return switch throw trap try until using var while workflow", StringComparer.OrdinalIgnoreCase);
    private static readonly FrozenSet<string> Sql = Words(
        "add all alter and as asc begin between by case check column commit constraint create cross default delete desc distinct drop else end " +
        "except exists false from full group having in index inner insert intersect into is join left like limit not null offset on or order outer " +
        "primary references right rollback select set table then true union unique update values view when where with", StringComparer.OrdinalIgnoreCase);
    private static readonly FrozenSet<string> Literal = Words("false null true");
    private static readonly FrozenSet<string> Primitive = Words(
        "any bigint bool boolean byte char decimal double dynamic float int long never number sbyte short string symbol uint ulong unknown ushort");

    internal static DiffLanguage ForFile(string? path)
    {
        return Path.GetExtension(path)?.ToLowerInvariant() switch
        {
            ".js" or ".mjs" or ".cjs" or ".ts" or ".mts" or ".cts" => DiffLanguage.JavaScript,
            ".jsx" or ".tsx" => DiffLanguage.Jsx,
            ".cs" or ".csx" => DiffLanguage.CSharp,
            ".c" or ".h" or ".cc" or ".cpp" or ".hpp" or ".java" or ".kt" or ".kts" or ".go" or ".rs"
                or ".m" or ".mm" or ".php" => DiffLanguage.CLike,
            ".swift" => DiffLanguage.Swift,
            ".py" or ".pyi" or ".pyw" => DiffLanguage.Python,
            ".sh" or ".bash" or ".zsh" or ".ksh" or ".bashrc" or ".zshrc" or ".zprofile" => DiffLanguage.Shell,
            ".ps1" or ".psm1" or ".psd1" => DiffLanguage.PowerShell,
            ".css" or ".scss" or ".less" => DiffLanguage.Css,
            ".json" or ".jsonc" or ".json5" => DiffLanguage.Json,
            ".html" or ".htm" or ".xml" or ".svg" or ".plist" or ".xaml" or ".csproj" or ".props" or ".targets"
                => DiffLanguage.Markup,
            ".yaml" or ".yml" or ".toml" => DiffLanguage.Yaml,
            ".sql" => DiffLanguage.Sql,
            _ => DiffLanguage.Plain
        };
    }

    internal static int Tokenize(ReadOnlySpan<char> line, DiffLanguage language, Span<CodeRange> tokens)
    {
        if (language == DiffLanguage.Plain || line.IsEmpty || line.Length > MaxLineLength)
            return 0;

        var keywords = KeywordSet(language).GetAlternateLookup<ReadOnlySpan<char>>();
        var primitive = Primitive.GetAlternateLookup<ReadOnlySpan<char>>();
        bool slashComment = language is DiffLanguage.JavaScript or DiffLanguage.Jsx or DiffLanguage.CSharp
            or DiffLanguage.CLike or DiffLanguage.Swift or DiffLanguage.Json;
        bool blockComment = slashComment || language is DiffLanguage.Css or DiffLanguage.Sql or DiffLanguage.PowerShell;
        bool markup = language is DiffLanguage.Markup or DiffLanguage.Jsx;
        bool tag = false, cssValue = false;
        int jsxExpressionDepth = 0;
        int cssSelector = language == DiffLanguage.Css ? line.IndexOf('{') : -1;
        int cursor = 0, count = 0;

        while (cursor < line.Length && count < Math.Min(tokens.Length, MaxTokens))
        {
            int start = cursor++;
            char current = line[start];
            char next = cursor < line.Length ? line[cursor] : '\0';
            char previous = start > 0 ? line[start - 1] : '\0';
            CodeInk ink;

            if ((slashComment && current == '/' && next == '/') ||
                (language == DiffLanguage.Sql && current == '-' && next == '-') ||
                (current == '#' && IsHashComment(language, previous)))
            {
                cursor = line.Length;
                ink = CodeInk.Comment;
            }
            else if (blockComment && current == '/' && next == '*')
            {
                cursor = FindEnd(line, start + 2, "*/");
                ink = CodeInk.Comment;
            }
            else if (language == DiffLanguage.PowerShell && current == '<' && next == '#')
            {
                cursor = FindEnd(line, start + 2, "#>");
                ink = CodeInk.Comment;
            }
            else if (markup && line[start..].StartsWith("<!--", StringComparison.Ordinal))
            {
                cursor = FindEnd(line, start + 4, "-->");
                ink = CodeInk.Comment;
            }
            else if (markup && current == '<' && (language == DiffLanguage.Markup || !IsWord(previous)) &&
                (IsWordStart(next) || next is '/' or '!' or '?' or '>'))
            {
                if (next is '/' or '!' or '?') cursor++;
                while (cursor < line.Length && IsMarkupName(line[cursor])) cursor++;
                tag = true;
                jsxExpressionDepth = 0;
                ink = CodeInk.Tag;
            }
            else
            {
                if (tag && language == DiffLanguage.Jsx)
                {
                    if (current == '{') jsxExpressionDepth++;
                    if (current == '}' && jsxExpressionDepth > 0) jsxExpressionDepth--;
                }
                bool attribute = tag && jsxExpressionDepth == 0;
                if (attribute && current == '>')
                {
                    tag = false;
                    ink = CodeInk.Tag;
                }
                else if (language == DiffLanguage.Markup && !tag)
                {
                    continue;
                }
                else if (current is '"' or '\'' ||
                    current == '`' && language is DiffLanguage.JavaScript or DiffLanguage.Jsx or DiffLanguage.Shell)
                {
                    cursor = FindQuotedEnd(line, start, language);
                    ink = language is DiffLanguage.Json or DiffLanguage.Yaml && NextIs(line, cursor, ':')
                        ? CodeInk.Property : CodeInk.String;
                }
                else if (!attribute && !IsWord(previous) && (IsDigit(current) ||
                    current == '.' && IsDigit(next) ||
                    current == '-' && IsDigit(next) && language is DiffLanguage.Css or DiffLanguage.Json))
                {
                    cursor = ReadNumber(line, start, language);
                    ink = CodeInk.Number;
                }
                else if (language == DiffLanguage.Css && current == '#' && cssValue)
                {
                    while (cursor < line.Length && char.IsAsciiHexDigit(line[cursor])) cursor++;
                    if (cursor - start is not (4 or 5 or 7 or 9) ||
                        cursor < line.Length && IsMarkupName(line[cursor])) continue;
                    ink = CodeInk.Number;
                }
                else if (IsWordStart(current) || current == '-' && language == DiffLanguage.Css ||
                    (current == '@' || current == '#' && language == DiffLanguage.Swift) &&
                        language is DiffLanguage.Css or DiffLanguage.Swift && IsWordStart(next))
                {
                    while (cursor < line.Length && IsIdentifierPart(line[cursor], language, attribute)) cursor++;
                    var word = line[start..cursor];
                    if (current is '@' or '#') ink = CodeInk.Keyword;
                    else if (attribute || language == DiffLanguage.Yaml && NextIs(line, cursor, ':') ||
                        language == DiffLanguage.Css && start > cssSelector && NextIs(line, cursor, ':')) ink = CodeInk.Property;
                    else if (keywords.Contains(word)) ink = CodeInk.Keyword;
                    else if (language is DiffLanguage.CSharp or DiffLanguage.CLike or DiffLanguage.JavaScript or DiffLanguage.Jsx or DiffLanguage.Swift
                        && (primitive.Contains(word) || char.IsUpper(current))) ink = CodeInk.Type;
                    else continue;
                }
                else
                {
                    if (language == DiffLanguage.Css)
                    {
                        if (current == ':' && start > cssSelector) cssValue = true;
                        if (current is '{' or '}' or ';') cssValue = false;
                    }
                    continue;
                }
            }
            tokens[count++] = new(start, cursor - start, ink);
        }
        return count;
    }

    private static FrozenSet<string> KeywordSet(DiffLanguage language) => language switch
    {
        DiffLanguage.JavaScript or DiffLanguage.Jsx => JavaScript,
        DiffLanguage.CSharp => CSharp,
        DiffLanguage.CLike => CLike,
        DiffLanguage.Swift => Swift,
        DiffLanguage.Python => Python,
        DiffLanguage.Shell => Shell,
        DiffLanguage.PowerShell => PowerShell,
        DiffLanguage.Json or DiffLanguage.Yaml => Literal,
        DiffLanguage.Sql => Sql,
        _ => Empty
    };

    private static FrozenSet<string> Words(string values, StringComparer? comparer = null) =>
        values.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToFrozenSet(comparer ?? StringComparer.Ordinal);

    private static bool IsHashComment(DiffLanguage language, char previous) => language switch
    {
        DiffLanguage.Python or DiffLanguage.PowerShell => true,
        DiffLanguage.Shell or DiffLanguage.Yaml => previous is '\0' or ';' or '|' or '&' or '(' or ')' || char.IsWhiteSpace(previous),
        _ => false
    };

    private static int FindEnd(ReadOnlySpan<char> line, int start, ReadOnlySpan<char> marker)
    {
        int index = line[start..].IndexOf(marker, StringComparison.Ordinal);
        return index < 0 ? line.Length : start + index + marker.Length;
    }

    private static int FindQuotedEnd(ReadOnlySpan<char> line, int start, DiffLanguage language)
    {
        char quote = line[start];
        bool doubled = language == DiffLanguage.Sql ||
            language == DiffLanguage.CSharp && start > 0 && line[start - 1] == '@' && quote == '"';
        bool escapes = !doubled && language != DiffLanguage.Markup && !(language == DiffLanguage.Shell && quote == '\'');
        char escape = language == DiffLanguage.PowerShell ? '`' : '\\';
        int cursor = start + 1;
        if (language is DiffLanguage.Python or DiffLanguage.Swift &&
            line.Length - start >= 3 && line[start + 1] == quote && line[start + 2] == quote)
        {
            Span<char> marker = [quote, quote, quote];
            return FindEnd(line, start + marker.Length, marker);
        }
        while (cursor < line.Length)
        {
            char current = line[cursor++];
            if (escapes && current == escape && cursor < line.Length) { cursor++; continue; }
            if (current != quote) continue;
            if (doubled && cursor < line.Length && line[cursor] == quote) { cursor++; continue; }
            break;
        }
        return cursor;
    }

    private static int ReadNumber(ReadOnlySpan<char> line, int start, DiffLanguage language)
    {
        int cursor = line[start] == '-' ? start + 1 : start;
        if (cursor + 1 < line.Length && line[cursor] == '0' && line[cursor + 1] is 'x' or 'X' or 'b' or 'B' or 'o' or 'O')
        {
            int radix = char.ToLowerInvariant(line[cursor + 1]) switch { 'b' => 2, 'o' => 8, _ => 16 };
            cursor += 2;
            while (cursor < line.Length && (line[cursor] == '_' || radix == 16 && char.IsAsciiHexDigit(line[cursor])
                || IsDigit(line[cursor]) && line[cursor] - '0' < radix)) cursor++;
        }
        else
        {
            while (cursor < line.Length && (IsDigit(line[cursor]) || line[cursor] == '_')) cursor++;
            if (cursor + 1 < line.Length && line[cursor] == '.' && IsDigit(line[cursor + 1]))
            {
                cursor++;
                while (cursor < line.Length && (IsDigit(line[cursor]) || line[cursor] == '_')) cursor++;
            }
            if (cursor < line.Length && line[cursor] is 'e' or 'E')
            {
                int exponent = cursor + 1;
                if (exponent < line.Length && line[exponent] is '+' or '-') exponent++;
                if (exponent < line.Length && IsDigit(line[exponent]))
                {
                    cursor = exponent + 1;
                    while (cursor < line.Length && IsDigit(line[cursor])) cursor++;
                }
            }
        }
        if (cursor < line.Length && language is DiffLanguage.JavaScript or DiffLanguage.Jsx && line[cursor] == 'n') cursor++;
        else if (language is DiffLanguage.CSharp or DiffLanguage.CLike)
            while (cursor < line.Length && line[cursor] is 'U' or 'u' or 'L' or 'l' or 'F' or 'f' or 'D' or 'd' or 'M' or 'm') cursor++;
        return Math.Max(start + 1, cursor);
    }

    private static bool NextIs(ReadOnlySpan<char> line, int cursor, char target)
    {
        while (cursor < line.Length && char.IsWhiteSpace(line[cursor])) cursor++;
        return cursor < line.Length && line[cursor] == target;
    }

    private static bool IsWordStart(char character) => char.IsLetter(character) || character is '_' or '$';
    private static bool IsWord(char character) => char.IsLetterOrDigit(character) || character is '_' or '$';
    private static bool IsMarkupName(char character) => IsWord(character) || character is ':' or '-' or '.';
    private static bool IsIdentifierPart(char character, DiffLanguage language, bool attribute) =>
        attribute ? IsMarkupName(character) : IsWord(character) ||
            character == '-' && language is DiffLanguage.Css or DiffLanguage.Yaml ||
            character == '.' && language == DiffLanguage.Yaml;
    private static bool IsDigit(char character) => char.IsAsciiDigit(character);
}
