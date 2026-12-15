using System.Text;
using System.Xml.Linq;

namespace Fx.ControlKit.Reports;

public partial class CrystalXmlReportLoader
{
    /// <summary>What the binder needs to know about a declared report parameter.</summary>
    [Flags]
    internal enum CommandParameterKind
    {
        /// <summary>A string prompt.</summary>
        Text = 0,
        /// <summary>A number or currency prompt.</summary>
        Number = 1,
        /// <summary>A date, time, date-time or boolean prompt.</summary>
        Other = 2,
        /// <summary>The prompt accepts several values.</summary>
        MultiValue = 4,
        /// <summary>Two declared parameters have this name once sanitized, so a reference does not say which is meant.</summary>
        Ambiguous = 8,
        /// <summary>The prompt takes a range, which has no single value.</summary>
        Range = 16
    }

    /// <summary>
    /// Binds the report parameters a Crystal Command names in its SQL.
    /// <para>
    /// A Command's text refers to a report parameter as <c>{?Name}</c>, and the original engine writes the prompt's
    /// value into the statement as text before sending it. Here a reference becomes the SQL parameter <c>@Name</c>
    /// (the sanitized name <see cref="ParseParameters"/> gives the prompt), so the value is bound and never becomes
    /// part of the statement text.
    /// </para>
    /// <para>
    /// A Command is bound whole or not at all. When one of its references cannot be bound with the same meaning, the
    /// Command is returned as written, so it runs as it did before binding existed (a reference in the statement
    /// fails at the server) and no bound value can be combined with an unread placeholder. Each such reference is
    /// reported through <paramref name="notBound"/>.
    /// </para>
    /// <list type="bullet">
    ///   <item><c>{?Name}</c> of a number, date, time or boolean prompt in the statement becomes <c>@Name</c>; after
    ///   <c>TOP</c> it becomes <c>(@Name)</c>.</item>
    ///   <item><c>'{?Name}'</c> becomes <c>@Name</c> for a string prompt and
    ///   <c>CAST(@Name AS nvarchar(4000))</c> for a number prompt, which keeps the comparison one of text.</item>
    ///   <item>A reference inside a longer literal, <c>'%{?Name}%'</c>, becomes
    ///   <c>('%' + CAST(@Name AS nvarchar(4000)) + '%')</c>.</item>
    ///   <item><c>IN {?Name}</c> and <c>IN ({?Name})</c> of a multi-value prompt become <c>= @Name</c>, the form
    ///   <see cref="MultiValueParameterRewriter"/> expands to one parameter per chosen value.</item>
    ///   <item>Comments, bracketed names and double-quoted names are copied as written.</item>
    /// </list>
    /// Not bound: a name the report does not declare, or declares twice once sanitized; a range prompt; a string
    /// prompt outside quotes (there the original engine writes its value as SQL text: a list, a column, a fragment);
    /// a multi-value prompt anywhere but <c>IN</c> or an equality (binding it would apply the first chosen value
    /// only); a date, time or boolean prompt inside a literal (its text form is the original engine's); a reference
    /// joined to a name, number or decimal point, which builds an identifier or a longer number from the value; a
    /// number that is an operand of <c>/ % &amp; | ^ ~</c> (the bound value is a decimal, the written one an
    /// integer); a literal that names a column (after <c>AS</c>) or stands in a Command that passes text to another
    /// server; a reference inside a bracketed or double-quoted name.
    /// </summary>
    /// <param name="sql">The Command's SQL as stored in the report.</param>
    /// <param name="describe">The declared parameter with this sanitized name, or null when the report declares none.</param>
    /// <param name="referenced">Receives the sanitized name of every parameter the bound Command names; nothing when
    /// the Command is returned as written.</param>
    /// <param name="notBound">Called with the sanitized name and the reason for each reference that cannot be bound.</param>
    internal static string BindCommandParameters(string sql, Func<string, CommandParameterKind?> describe,
        ICollection<string>? referenced = null, Action<string, string>? notBound = null)
    {
        if (string.IsNullOrEmpty(sql) || !sql.Contains("{?", StringComparison.Ordinal)) return sql;

        var output = new StringBuilder(sql.Length + 32);
        var bound = new List<string>();
        var left = false;
        void Leave(string parameter, string reason)
        {
            left = true;
            notBound?.Invoke(parameter, reason);
        }
        // Where each copied comment lies in the output: the look-back for IN, NOT, = and TOP steps over them.
        var comments = new List<(int Start, int End)>();
        var passesText = PassesTextElsewhere(sql);
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if ((c == '-' && next == '-') || (c == '/' && next == '*'))
            {
                var end = c == '-' ? LineEnd(sql, i) : BlockCommentEnd(sql, i);
                var start = output.Length;
                output.Append(sql, i, end - i);
                comments.Add((start, output.Length));
                i = end;
                continue;
            }

            if (c == '[' || c == '"')
            {
                var end = DelimitedEnd(sql, i, c == '[' ? ']' : '"', out _);
                for (var at = sql.IndexOf("{?", i, end - i, StringComparison.Ordinal); at >= 0;
                     at = at + 2 < end ? sql.IndexOf("{?", at + 2, end - at - 2, StringComparison.Ordinal) : -1)
                    if (TryReadParameter(sql, at, out var inName, out var inAfter) && inAfter <= end)
                        Leave(inName, "it is inside a bracketed or double-quoted name");
                output.Append(sql, i, end - i);
                i = end;
                continue;
            }

            if (c == '\'')
            {
                var end = DelimitedEnd(sql, i, '\'', out var closed);
                var following = end < sql.Length ? sql[end] : '\0';
                if (!closed || !AppendLiteral(output, comments, passesText, sql.Substring(i + 1, end - i - 2), following, describe, bound, Leave))
                    output.Append(sql, i, end - i);
                i = end;
                continue;
            }

            if (c == '{' && next == '?' && TryReadParameter(sql, i, out var name, out var after))
            {
                var resume = AppendReference(output, comments, sql, name, after, describe, Leave);
                if (resume < 0)
                {
                    output.Append(sql, i, after - i);
                    i = after;
                }
                else
                {
                    bound.Add(name);
                    i = resume;
                }
                continue;
            }

            output.Append(c);
            i++;
        }
        if (left) return sql;
        if (referenced is not null)
            foreach (var parameter in bound) referenced.Add(parameter);
        return output.ToString();
    }

    private const string AmbiguousName = "more than one declared parameter has this name once sanitized";
    private const string RangeHasNoValue = "a range parameter has no single value";

    // Writes the bound form of a reference that stands in the statement. Returns the source index to continue from,
    // or -1, having written nothing, when the reference is to be copied as written.
    private static int AppendReference(StringBuilder output, List<(int Start, int End)> comments, string sql, string name, int after,
        Func<string, CommandParameterKind?> describe, Action<string, string>? notBound)
    {
        int Refuse(string reason)
        {
            notBound?.Invoke(name, reason);
            return -1;
        }

        if (describe(name) is not { } kind) return Refuse("the report declares no such parameter");
        if (kind.HasFlag(CommandParameterKind.Ambiguous)) return Refuse(AmbiguousName);
        if (kind.HasFlag(CommandParameterKind.Range)) return Refuse(RangeHasNoValue);

        var previous = output.Length > 0 ? output[^1] : '\0';
        var following = after < sql.Length ? sql[after] : '\0';
        if (IsNamePart(previous) || previous == '.' || IsNamePart(following) || following == '.')
            return Refuse("it is joined to a name, a number or a decimal point");

        // Outside quotes the original engine writes a string prompt's value as SQL text, which a bound value is not.
        if ((kind & (CommandParameterKind.Number | CommandParameterKind.Other | CommandParameterKind.MultiValue)) == 0)
            return Refuse("a string parameter outside quotes is SQL text; write '{?Name}' to compare it as a value");

        var length = StatementEnd(output, output.Length, comments);
        if (!kind.HasFlag(CommandParameterKind.MultiValue))
        {
            // A number is bound as a decimal; written into the text it is an integer, and these operators tell them apart.
            if (kind.HasFlag(CommandParameterKind.Number))
            {
                var next = after;
                while (next < sql.Length && char.IsWhiteSpace(sql[next])) next++;
                var operatorAfter = next < sql.Length && sql[next] is '/' or '%' or '&' or '|' or '^'
                    && !(sql[next] == '/' && next + 1 < sql.Length && sql[next + 1] == '*');
                if (operatorAfter || (length > 0 && output[length - 1] is '/' or '%' or '&' or '|' or '^' or '~'))
                    return Refuse("a number in integer division or bit arithmetic would be bound as a decimal");
            }

            // TOP takes a variable only in brackets.
            var top = EndsWithWord(output, length, "TOP");
            output.Append(top ? "(@" : "@").Append(name);
            if (top) output.Append(')');
            return after;
        }

        // A multi-value prompt: IN {?Name}, IN ({?Name}) and an equality take the form the multi-value rewrite expands.
        var parenthesised = length > 0 && output[length - 1] == '(';
        var closing = after;
        if (parenthesised)
        {
            while (closing < sql.Length && char.IsWhiteSpace(sql[closing])) closing++;
            if (closing >= sql.Length || sql[closing] != ')') parenthesised = false;
            else length = StatementEnd(output, length - 1, comments);
        }

        if (EndsWithWord(output, length, "IN") && !EndsWithWord(output, StatementEnd(output, length - 2, comments), "NOT"))
        {
            var resume = parenthesised ? closing + 1 : after;
            output.Length = length - 2;
            comments.RemoveAll(comment => comment.End > output.Length);
            output.Append("= @").Append(name);
            if (resume < sql.Length && IsNamePart(sql[resume])) output.Append(' ');
            return resume;
        }

        if (!parenthesised && length > 0 && output[length - 1] == '='
            && (length == 1 || output[length - 2] is not ('<' or '>' or '!')))
        {
            output.Append('@').Append(name);
            return after;
        }

        return Refuse("a multi-value parameter can be bound only in IN (...) or an equality");
    }

    // Writes a literal that refers to parameters as its text joined to the bound values. Returns false, writing
    // nothing, when the literal holds no reference or one that cannot be bound, so the caller copies it as written.
    private static bool AppendLiteral(StringBuilder output, List<(int Start, int End)> comments, bool passesText, string body, char following,
        Func<string, CommandParameterKind?> describe, ICollection<string>? referenced, Action<string, string>? notBound)
    {
        if (!body.Contains("{?", StringComparison.Ordinal)) return false;

        var parts = new List<(CommandParameterKind? Parameter, string Text)>();
        var text = new StringBuilder();
        var i = 0;
        while (i < body.Length)
        {
            if (body[i] == '{' && i + 1 < body.Length && body[i + 1] == '?' && TryReadParameter(body, i, out var name, out var after))
            {
                var kind = describe(name);
                var reason = kind is null ? "the report declares no such parameter"
                    : kind.Value.HasFlag(CommandParameterKind.Ambiguous) ? AmbiguousName
                    : kind.Value.HasFlag(CommandParameterKind.Range) ? RangeHasNoValue
                    : kind.Value.HasFlag(CommandParameterKind.MultiValue) ? "a multi-value parameter can be bound only in IN (...) or an equality"
                    : kind.Value.HasFlag(CommandParameterKind.Other) ? "a date, time or boolean parameter inside a literal has no bound form"
                    : null;
                if (reason is not null)
                {
                    notBound?.Invoke(name, reason);
                    return false;
                }
                if (text.Length > 0) { parts.Add((null, text.ToString())); text.Clear(); }
                parts.Add((kind, name));
                i = after;
                continue;
            }
            text.Append(body[i]);
            i++;
        }
        if (!parts.Exists(part => part.Parameter is not null)) return false;
        if (text.Length > 0) parts.Add((null, text.ToString()));

        // An N prefix belongs to the literal as a whole; each text piece carries it instead.
        var national = output.Length > 0 && output[^1] is 'N' or 'n' && (output.Length == 1 || !IsNamePart(output[^2]));

        // Where only a constant may stand, the literal cannot become a parameter or an expression.
        var constantOnly = passesText ? "the Command passes text to another server, where a literal must stay a constant"
            : EndsWithWord(output, StatementEnd(output, output.Length - (national ? 1 : 0), comments), "AS") ? "a literal after AS names a column"
            : null;
        if (constantOnly is not null)
        {
            notBound?.Invoke(parts.Find(part => part.Parameter is not null).Text, constantOnly);
            return false;
        }
        if (national) output.Length--;
        if (output.Length > 0 && IsNamePart(output[^1])) output.Append(' ');

        foreach (var (parameter, value) in parts)
            if (parameter is not null) referenced?.Add(value);

        if (parts.Count == 1 && parts[0].Parameter is { } only)
        {
            var single = parts[0].Text;
            if (only.HasFlag(CommandParameterKind.Number)) output.Append("CAST(@").Append(single).Append(" AS nvarchar(4000))");
            else
            {
                output.Append('@').Append(single);
                if (IsNamePart(following)) output.Append(' ');
            }
            return true;
        }

        output.Append('(');
        for (var index = 0; index < parts.Count; index++)
        {
            if (index > 0) output.Append(" + ");
            var (parameter, value) = parts[index];
            if (parameter is not null) output.Append("CAST(@").Append(value).Append(" AS nvarchar(4000))");
            else output.Append(national ? "N'" : "'").Append(value).Append('\'');
        }
        output.Append(')');
        return true;
    }

    // Reads "{?Name}" at <paramref name="start"/>. A name is one line, holds no brace, and keeps at least one
    // letter, digit or underscore once sanitized.
    private static bool TryReadParameter(string text, int start, out string name, out int after)
    {
        name = "";
        after = start;
        for (var i = start + 2; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '{' or '\r' or '\n') return false;
            if (c != '}') continue;
            name = SanitizeParamName(text.Substring(start + 2, i - start - 2));
            after = i + 1;
            return name.Length > 0;
        }
        return false;
    }

    private static int LineEnd(string sql, int start)
    {
        var end = sql.IndexOfAny(['\r', '\n'], start);
        return end < 0 ? sql.Length : end;
    }

    // The index after a block comment; T-SQL block comments nest. An unterminated comment runs to the end.
    private static int BlockCommentEnd(string sql, int start)
    {
        var depth = 0;
        var i = start;
        while (i < sql.Length)
        {
            if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*') { depth++; i += 2; continue; }
            if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/')
            {
                depth--;
                i += 2;
                if (depth == 0) return i;
                continue;
            }
            i++;
        }
        return sql.Length;
    }

    // The index after a quoted run that starts at <paramref name="start"/>; a doubled closing character stays inside.
    // An unterminated run goes to the end and is not closed.
    private static int DelimitedEnd(string sql, int start, char close, out bool closed)
    {
        for (var i = start + 1; i < sql.Length; i++)
        {
            if (sql[i] != close) continue;
            if (i + 1 < sql.Length && sql[i + 1] == close) { i++; continue; }
            closed = true;
            return i + 1;
        }
        closed = false;
        return sql.Length;
    }

    // The end of the statement text before <paramref name="length"/>: white space and copied comments are stepped over.
    private static int StatementEnd(StringBuilder text, int length, List<(int Start, int End)> comments)
    {
        while (true)
        {
            while (length > 0 && char.IsWhiteSpace(text[length - 1])) length--;
            var index = comments.FindLastIndex(comment => comment.End == length);
            if (index < 0) return Math.Max(length, 0);
            length = comments[index].Start;
        }
    }

    private static bool EndsWithWord(StringBuilder text, int length, string word)
    {
        if (length < word.Length) return false;
        for (var i = 0; i < word.Length; i++)
            if (char.ToUpperInvariant(text[length - word.Length + i]) != word[i]) return false;
        return length == word.Length || !IsNamePart(text[length - word.Length - 1]);
    }

    // OPENQUERY, OPENROWSET and OPENDATASOURCE take their text as a constant and send it on.
    private static bool PassesTextElsewhere(string sql) =>
        sql.Contains("OPENQUERY", StringComparison.OrdinalIgnoreCase)
        || sql.Contains("OPENROWSET", StringComparison.OrdinalIgnoreCase)
        || sql.Contains("OPENDATASOURCE", StringComparison.OrdinalIgnoreCase);

    private static bool IsNamePart(char c) => char.IsLetterOrDigit(c) || c is '_' or '@' or '#' or '$';

    /// <summary>The report's own prompts by sanitized name, as the Command binder needs them: the declarations
    /// <see cref="ParseParameters"/> reads. Of two that sanitize alike the first is kept and marked ambiguous.</summary>
    private static Dictionary<string, CommandParameterKind> CommandParameterKinds(XElement report)
    {
        var kinds = new Dictionary<string, CommandParameterKind>(StringComparer.OrdinalIgnoreCase);
        var rawNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in report.Descendants("ParameterFieldDefinition").Where(IsPromptDeclaration))
        {
            var raw = (string?)parameter.Attribute("Name") ?? "";
            var name = SanitizeParamName(raw);
            if (name.Length == 0) continue;
            if (rawNames.TryGetValue(name, out var first))
            {
                // The same parameter declared again is not a second one.
                if (!string.Equals(first, raw, StringComparison.OrdinalIgnoreCase)) kinds[name] |= CommandParameterKind.Ambiguous;
                continue;
            }
            rawNames[name] = raw;
            var kind = ((string?)parameter.Attribute("ParameterValueKind") ?? "StringParameter") switch
            {
                "StringParameter" => CommandParameterKind.Text,
                "NumberParameter" or "CurrencyParameter" => CommandParameterKind.Number,
                _ => CommandParameterKind.Other
            };
            if (string.Equals((string?)parameter.Attribute("EnableAllowMultipleValue"), "True", StringComparison.OrdinalIgnoreCase))
                kind |= CommandParameterKind.MultiValue;
            if ((string?)parameter.Attribute("DiscreteOrRangeKind") is "RangeValue" or "DiscreteAndRangeValue")
                kind |= CommandParameterKind.Range;
            kinds[name] = kind;
        }
        return kinds;
    }

    /// <summary>A parameter the report itself prompts for: a report parameter, not one a subreport link supplies,
    /// and not one that belongs to a subreport.</summary>
    private static bool IsPromptDeclaration(XElement parameter) =>
        (string?)parameter.Attribute("ParameterType") == "ReportParameter"
        && !string.Equals((string?)parameter.Attribute("IsLinkedToSubreport"), "True", StringComparison.OrdinalIgnoreCase)
        && !parameter.Ancestors("SubReports").Any();
}
