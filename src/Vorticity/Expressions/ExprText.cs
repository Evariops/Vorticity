using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;
using Vorticity.Compute;

namespace Vorticity.Expressions;

/// <summary>
/// The filter grammar, printed and parsed:
/// <code>
/// expr      := and ( "or" and )*
/// and       := unary ( "and" unary )*
/// unary     := "not" unary | "(" expr ")" | predicate
/// predicate := field op ( literal | field )
///            | field ["not"] "in" "(" literal ( "," literal )* ")"
///            | field "is" ["not"] "null"
///            | field "like" text [ "escape" text ]
///            | field "starts" "with" text
///            | field "has" "token" text
///            | field "contains" literal
///            | field "exists"
/// op        := "=" | "!=" | "&lt;&gt;" | "&lt;" | "&lt;=" | "&gt;" | "&gt;="
/// literal   := 'text' | number | true | false | null | ?N
///              where a number without a point or an exponent is a long, or a ulong past it, and any other
///              number a double, an integer past a ulong included; ?N is the parameter N given beside the text
/// field     := name ( "." name )* step* [ "." read "(" ")" ]
///              where a name is an identifier or a "double-quoted" string
/// step      := "[" 'key' "]" | "[" index "]"
/// read      := AsInt64 | AsDouble | AsString | AsBool | AsTimestamp | ToInt64 | ToDouble
/// </code>
/// Keywords are case-insensitive; a quote inside a quoted text or name is doubled. A step or a read
/// makes the field a path of a variant column: its keys whole, dots included, and what its value is
/// read as. A path with no read is read as the literal it is compared with is: an integer as
/// <c>AsInt64</c>, a float as <c>AsDouble</c>, text as <c>AsString</c>, a boolean as <c>AsBool</c>.
/// </summary>
internal static class ExprText
{
    internal static string Format(VortexExpr expr)
    {
        StringBuilder text = new StringBuilder();
        Append(text, expr, parentIsAnd: null);
        return text.ToString();
    }

    internal static VortexExpr Parse(ReadOnlySpan<char> text) => Parse(text, null);

    /// <summary>Parses <paramref name="text"/>, where <c>?N</c> stands for the literal <paramref name="parameters"/>[N].</summary>
    internal static VortexExpr Parse(ReadOnlySpan<char> text, IReadOnlyList<FilterLiteral>? parameters)
    {
        List<Token> tokens = Tokenize(text, parameters);
        int at = 0;
        VortexExpr expr = ParseOr(tokens, ref at, 0);
        if (at != tokens.Count)
        {
            throw new FormatException($"Unexpected '{tokens[at].Text}' at position {tokens[at].Position} of the filter.");
        }

        return expr;
    }

    private static void Append(StringBuilder text, VortexExpr expr, bool? parentIsAnd)
    {
        switch (expr)
        {
            case LogicalExpr { IsAnd: true, Right: InExpr { Projects: not null } } projected:
                // A column's set of a tuple's values, written beside the tuples, which the text reads back.
                Append(text, projected.Left, parentIsAnd);
                return;
            case TupleInExpr tuples:
                text.Append('(');
                for (int column = 0; column < tuples.Arity; column++)
                {
                    text.Append(column == 0 ? string.Empty : ", ");
                    AppendField(text, tuples.Fields[column]);
                }

                text.Append(") in (");
                for (int t = 0; t < tuples.Count; t++)
                {
                    text.Append(t == 0 ? "(" : ", (");
                    ReadOnlySpan<FilterLiteral> values = tuples.Tuple(t);
                    for (int column = 0; column < values.Length; column++)
                    {
                        text.Append(column == 0 ? string.Empty : ", ");
                        AppendLiteral(text, values[column]);
                    }

                    text.Append(')');
                }

                text.Append(')');
                return;
            case LogicalExpr logical:
                bool wrap = parentIsAnd is { } parent && parent != logical.IsAnd;
                if (wrap)
                {
                    text.Append('(');
                }

                Append(text, logical.Left, logical.IsAnd);
                text.Append(logical.IsAnd ? " and " : " or ");
                Append(text, logical.Right, logical.IsAnd);
                if (wrap)
                {
                    text.Append(')');
                }

                return;
            case NotExpr negation:
                text.Append("not (");
                Append(text, negation.Operand, parentIsAnd: null);
                text.Append(')');
                return;
            case VariantFilterExpr fence:
                Append(text, fence.Inner, parentIsAnd);
                return;
            case ComparisonExpr { Field: VariantFieldExpr { Read: VariantRead.Has }, Op: ComparisonOp.Equal, Value.Kind: FilterLiteralKind.Bool } presence
                when presence.Value.BoolValue:
                AppendField(text, presence.Field);
                text.Append(" exists");
                return;
            case ComparisonExpr comparison:
                AppendField(text, comparison.Field);
                text.Append(' ').Append(Operator(comparison.Op)).Append(' ');
                AppendLiteral(text, comparison.Value);
                return;
            case ColumnComparisonExpr columns:
                AppendField(text, columns.Left);
                text.Append(' ').Append(Operator(columns.Op)).Append(' ');
                AppendField(text, columns.Right);
                return;
            case NullCheckExpr check:
                AppendField(text, check.Field);
                text.Append(check.IsNull ? " is null" : " is not null");
                return;
            case InExpr membership:
                AppendField(text, membership.Field);
                text.Append(" in (");
                for (int i = 0; i < membership.Literals.Length; i++)
                {
                    if (i != 0)
                    {
                        text.Append(", ");
                    }

                    AppendLiteral(text, membership.Literals[i]);
                }

                text.Append(')');
                return;
            case TypedInExpr typed:
                AppendField(text, typed.Field);
                text.Append(" in (");
                for (int i = 0; i < typed.Count; i++)
                {
                    if (i != 0)
                    {
                        text.Append(", ");
                    }

                    AppendLiteral(text, typed.Shown(i));
                }

                text.Append(')');
                return;
            case StringMatchExpr match:
                AppendField(text, match.Field);
                text.Append(match.Op switch
                {
                    StringMatchOp.StartsWith => " starts with ",
                    StringMatchOp.Contains => " contains ",
                    StringMatchOp.Token => " has token ",
                    _ => " like ",
                });
                AppendLiteral(text, match.Pattern);
                if (match.Op == StringMatchOp.Like && match.Escape != (byte)'\\')
                {
                    // As a literal: a quote doubled, a byte past ASCII in hexadecimal, as the parser reads them back.
                    text.Append(" escape ");
                    AppendLiteral(text, FilterLiteral.From([match.Escape]));
                }

                return;
            case ListContainsExpr contains:
                AppendField(text, contains.Field);
                text.Append(" contains ");
                AppendLiteral(text, contains.Value);
                return;
            case FieldExpr field:
                AppendField(text, field);
                return;
            case LiteralExpr literal:
                AppendLiteral(text, literal.Value);
                return;
            default:
                text.Append(expr.Kind);
                return;
        }
    }

    private static string Operator(ComparisonOp op) => op switch
    {
        ComparisonOp.Equal => "=",
        ComparisonOp.NotEqual => "!=",
        ComparisonOp.Less => "<",
        ComparisonOp.LessOrEqual => "<=",
        ComparisonOp.Greater => ">",
        _ => ">=",
    };

    private static void AppendField(StringBuilder text, FieldExpr field)
    {
        // A variant's path: its column, each key quoted whole, and what its value is read as.
        if (field is VariantFieldExpr path)
        {
            AppendField(text, path.Column);
            text.Append(string.Concat(path.Steps));
            if (path.Read != VariantRead.Has)
            {
                text.Append('.').Append(path.Read).Append("()");
            }

            return;
        }

        string[] names = field.Segments ?? field.Path.Split('.');
        for (int i = 0; i < names.Length; i++)
        {
            if (i != 0)
            {
                text.Append('.');
            }

            string name = names[i];
            if (IsIdentifier(name) && !IsKeyword(name))
            {
                text.Append(name);
            }
            else
            {
                text.Append('"').Append(name.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
            }
        }

        // A value expression shows its functions and its table, which the grammar does not read back.
        if (field is Compute.FunctionFieldExpr or Compute.MappedFieldExpr)
        {
            text.Append(field.Key, field.Path.Length, field.Key.Length - field.Path.Length);
        }
    }

    private static void AppendLiteral(StringBuilder text, FilterLiteral literal)
    {
        switch (literal.Kind)
        {
            case FilterLiteralKind.Null:
                text.Append("null");
                return;
            case FilterLiteralKind.Bool:
                text.Append(literal.BoolValue ? "true" : "false");
                return;
            case FilterLiteralKind.Signed:
                text.Append(literal.SignedValue.ToString(CultureInfo.InvariantCulture));
                return;
            case FilterLiteralKind.Unsigned:
                text.Append(literal.UnsignedValue.ToString(CultureInfo.InvariantCulture));
                return;
            case FilterLiteralKind.Float:
                string number = literal.FloatValue.ToString("R", CultureInfo.InvariantCulture);
                text.Append(number);
                if (double.IsFinite(literal.FloatValue) && number.AsSpan().IndexOfAny('.', 'E', 'e') < 0)
                {
                    text.Append(".0");
                }

                return;
            default:
                ReadOnlySpan<byte> bytes = literal.BytesValue;
                if (Utf8.IsValid(bytes))
                {
                    text.Append('\'').Append(Encoding.UTF8.GetString(bytes).Replace("'", "''", StringComparison.Ordinal)).Append('\'');
                }
                else
                {
                    text.Append("x'").Append(Convert.ToHexString(bytes)).Append('\'');
                }

                return;
        }
    }

    private static VortexExpr ParseOr(List<Token> tokens, ref int at, int nesting)
    {
        VortexExpr left = ParseAnd(tokens, ref at, nesting);
        while (IsWord(tokens, at, "or"))
        {
            Token or = tokens[at++];
            VortexExpr right = ParseAnd(tokens, ref at, nesting);
            if (ExprDepth.TooDeep(left, right))
            {
                return ParseRun(isAnd: false, left, or.Position, right, tokens, ref at, nesting);
            }

            left = Expr.Logical(false, left, right);
        }

        return left;
    }

    private static VortexExpr ParseAnd(List<Token> tokens, ref int at, int nesting)
    {
        VortexExpr left = ParseUnary(tokens, ref at, nesting);
        while (IsWord(tokens, at, "and"))
        {
            Token and = tokens[at++];
            VortexExpr right = ParseUnary(tokens, ref at, nesting);
            if (ExprDepth.TooDeep(left, right))
            {
                return ParseRun(isAnd: true, left, and.Position, right, tokens, ref at, nesting);
            }

            left = Expr.Logical(true, left, right);
        }

        return left;
    }

    /// <summary>
    /// The rest of a run of one operator whose next node, at <paramref name="position"/>, would nest
    /// past the evaluator's depth as the run leans: the run so far taken apart into its operands,
    /// then <paramref name="right"/> and every operand after it, read whole and joined as a balanced
    /// tree of one node between two operands. When a deep operand would put that tree past the depth
    /// too, the run is joined one operand at a time as a join past the depth goes, and refused at
    /// the operator where even that goes too deep.
    /// </summary>
    private static VortexExpr ParseRun(
        bool isAnd, VortexExpr left, int position, VortexExpr right, List<Token> tokens, ref int at, int nesting)
    {
        string word = isAnd ? "and" : "or";

        // Lists of their own: the operands are references, which no block of the pool holds, and a run is parsed
        // once, as its text is read.
        List<VortexExpr> operands = [];
        List<int> operators = [];
        Expr.Flatten(isAnd, left, operands);
        int taken = operands.Count;
        operators.Add(position);
        operands.Add(right);
        while (IsWord(tokens, at, word))
        {
            operators.Add(tokens[at++].Position);
            operands.Add(isAnd ? ParseUnary(tokens, ref at, nesting) : ParseAnd(tokens, ref at, nesting));
        }

        ReadOnlySpan<VortexExpr> run = CollectionsMarshal.AsSpan(operands);
        if (Expr.Balance(isAnd, run) is { } balanced)
        {
            return balanced;
        }

        // The operands taken apart were joined within the depth as the run leaned: one refused
        // among them is reported at the operator that brought the run here.
        VortexExpr joined = run[0];
        for (int i = 1; i < run.Length; i++)
        {
            joined = ExprDepth.TooDeep(joined, run[i])
                ? throw TooDeep(operators[Math.Max(i - taken, 0)])
                : Expr.Joined(isAnd, joined, run[i]);
        }

        return joined;
    }

    /// <remarks>
    /// Each <c>not</c> and each parenthesis recurses, so their nesting is bounded before the
    /// recursion: a filter nested deeper than the evaluator takes would otherwise exhaust the stack
    /// here, which ends the process.
    /// </remarks>
    private static VortexExpr ParseUnary(List<Token> tokens, ref int at, int nesting)
    {
        bool not = IsWord(tokens, at, "not");
        if (!not && !IsSymbol(tokens, at, "("))
        {
            return ParsePredicate(tokens, ref at);
        }

        if (!not && TryParseTuples(tokens, ref at) is { } tuples)
        {
            return tuples;
        }

        Token opening = tokens[at++];
        if (nesting == FilterEvaluator.MaxDepth)
        {
            throw TooDeep(opening.Position);
        }

        if (not)
        {
            VortexExpr operand = ParseUnary(tokens, ref at, nesting + 1);
            return ExprDepth.TooDeep(operand, operand) ? throw TooDeep(opening.Position) : Expr.Not(operand);
        }

        VortexExpr inner = ParseOr(tokens, ref at, nesting + 1);
        Expect(tokens, ref at, ")");
        return inner;
    }

    /// <summary>
    /// <c>(a, b) [not] in ((1, 'x'), (2, 'y'))</c> at <paramref name="at"/>, which moves past it; null, <paramref name="at"/>
    /// where it was, when the parenthesis opens a group rather than columns followed by <c>in</c>.
    /// </summary>
    private static VortexExpr? TryParseTuples(List<Token> tokens, ref int at)
    {
        if (at + 1 >= tokens.Count || tokens[at + 1].Kind is not (TokenKind.Name or TokenKind.QuotedName) || IsLiteralWord(tokens[at + 1]))
        {
            return null;
        }

        List<FieldExpr> fields = [];
        int next = at + 1;
        try
        {
            fields.Add(ParseField(tokens, ref next));
            while (IsSymbol(tokens, next, ","))
            {
                next++;
                fields.Add(ParseField(tokens, ref next));
            }
        }
        catch (FormatException)
        {
            return null;
        }

        bool negated = IsWord(tokens, next + 1, "not") && IsWord(tokens, next + 2, "in");
        if (fields.Count < 2 || !IsSymbol(tokens, next, ")") || !(negated || IsWord(tokens, next + 1, "in")))
        {
            return null;
        }

        Token opening = tokens[at];
        if (fields.Count > TupleInExpr.MostColumns || fields.Exists(static field => field is not ColumnFieldExpr))
        {
            throw new FormatException($"A tuple at position {opening.Position} holds 2 to {TupleInExpr.MostColumns} columns, each a column or a field of one.");
        }

        at = next + (negated ? 3 : 2);
        Expect(tokens, ref at, "(");
        List<FilterLiteral> values = [];
        while (!IsSymbol(tokens, at, ")"))
        {
            if (values.Count > 0)
            {
                Expect(tokens, ref at, ",");
            }

            Expect(tokens, ref at, "(");
            for (int column = 0; column < fields.Count; column++)
            {
                if (column > 0)
                {
                    Expect(tokens, ref at, ",");
                }

                values.Add(ParseLiteral(tokens, ref at));
            }

            Expect(tokens, ref at, ")");
        }

        Expect(tokens, ref at, ")");
        VortexExpr tuples = TupleInExpr.Of([.. fields], [.. values]);
        return negated ? Expr.Not(tuples) : tuples;
    }

    private static FormatException TooDeep(int position) =>
        new FormatException($"The filter nests deeper than {FilterEvaluator.MaxDepth} levels at position {position}.");

    private static VortexExpr ParsePredicate(List<Token> tokens, ref int at)
    {
        FieldExpr field = ParseField(tokens, ref at);
        Token next = Next(tokens, at, "an operator after the field");
        if (next.Kind == TokenKind.Symbol && next.Text is "=" or "==" or "!=" or "<>" or "<" or "<=" or ">" or ">=")
        {
            at++;
            ComparisonOp op = next.Text switch
            {
                "=" or "==" => ComparisonOp.Equal,
                "!=" or "<>" => ComparisonOp.NotEqual,
                "<" => ComparisonOp.Less,
                "<=" => ComparisonOp.LessOrEqual,
                ">" => ComparisonOp.Greater,
                _ => ComparisonOp.GreaterOrEqual,
            };

            Token operand = Next(tokens, at, "a literal or a column after the operator");
            if (operand.Kind is TokenKind.Name or TokenKind.QuotedName && !IsLiteralWord(operand))
            {
                FieldExpr right = ParseField(tokens, ref at);
                return VariantFilterExpr.Of(new ColumnComparisonExpr(Read(field, null, next.Position), op, Read(right, null, operand.Position)));
            }

            FilterLiteral literal = ParseLiteral(tokens, ref at);
            return VariantFilterExpr.Of(new ComparisonExpr(Read(field, literal.Kind, next.Position), op, literal));
        }

        if (IsWord(tokens, at, "exists"))
        {
            at++;
            if (field is not UnreadPath unread)
            {
                throw new FormatException($"'exists' at position {next.Position} follows a path of a variant column, with no read: Attributes['key'] exists.");
            }

            return VariantFilterExpr.Of(new ComparisonExpr(new VariantFieldExpr(unread.Column, unread.Steps, VariantRead.Has), ComparisonOp.Equal, FilterLiteral.From(true)));
        }

        if (IsWord(tokens, at, "is"))
        {
            at++;
            bool not = IsWord(tokens, at, "not");
            if (not)
            {
                at++;
            }

            ExpectWord(tokens, ref at, "null");
            return VariantFilterExpr.Of(new NullCheckExpr(Read(field, null, next.Position), isNull: !not));
        }

        bool negated = false;
        if (IsWord(tokens, at, "not") && IsWord(tokens, at + 1, "in"))
        {
            negated = true;
            at++;
        }

        if (IsWord(tokens, at, "in"))
        {
            at++;
            Expect(tokens, ref at, "(");
            List<FilterLiteral> values = [ParseLiteral(tokens, ref at)];
            while (IsSymbol(tokens, at, ","))
            {
                at++;
                values.Add(ParseLiteral(tokens, ref at));
            }

            Expect(tokens, ref at, ")");
            // The first value that is not null says what a path written without a read is read as.
            FilterLiteralKind found = values.Find(value => value.Kind != FilterLiteralKind.Null).Kind;
            FilterLiteralKind? first = found == FilterLiteralKind.Null ? null : found;
            VortexExpr membership = VariantFilterExpr.Of(Expr.In(Read(field, first, next.Position), [.. values]));
            return negated ? Expr.Not(membership) : membership;
        }

        if (IsWord(tokens, at, "like"))
        {
            at++;
            FilterLiteral pattern = ParseLiteral(tokens, ref at);
            byte escape = (byte)'\\';
            if (IsWord(tokens, at, "escape"))
            {
                at++;
                FilterLiteral escapeText = ParseLiteral(tokens, ref at);
                if (escapeText.Kind != FilterLiteralKind.Bytes || escapeText.BytesValue.Length != 1)
                {
                    throw new FormatException("An escape is one ASCII character in quotes.");
                }

                escape = escapeText.BytesValue[0];
            }

            return VariantFilterExpr.Of(Expr.Like(Read(field, FilterLiteralKind.Bytes, next.Position), pattern, escape));
        }

        if (IsWord(tokens, at, "starts") && IsWord(tokens, at + 1, "with"))
        {
            at += 2;
            return VariantFilterExpr.Of(Expr.StartsWith(Read(field, FilterLiteralKind.Bytes, next.Position), ParseLiteral(tokens, ref at)));
        }

        if (IsWord(tokens, at, "has") && IsWord(tokens, at + 1, "token"))
        {
            at += 2;
            FilterLiteral token = ParseLiteral(tokens, ref at);
            if (token.Kind != FilterLiteralKind.Bytes || !Indexes.Tokens.IsWord(token.BytesValue))
            {
                throw new FormatException($"'has token' at position {next.Position} looks for one word in quotes: letters, digits and non-ASCII characters, no separator.");
            }

            return VariantFilterExpr.Of(Expr.HasToken(Read(field, FilterLiteralKind.Bytes, next.Position), token));
        }

        if (IsWord(tokens, at, "contains"))
        {
            at++;
            FilterLiteral value = ParseLiteral(tokens, ref at);
            if (value.Kind == FilterLiteralKind.Bytes)
            {
                return VariantFilterExpr.Of(Expr.Contains(Read(field, FilterLiteralKind.Bytes, next.Position), value));
            }

            return field is UnreadPath or VariantFieldExpr
                ? throw new FormatException($"'contains' at position {next.Position} looks for text in a path of a variant column, not for {value.Kind}.")
                : Expr.ListContains(field, value);
        }

        throw new FormatException($"Expected an operator, 'is', 'in', 'like', 'starts with', 'has token' or 'contains' at position {next.Position}, not '{next.Text}'.");
    }

    private static FieldExpr ParseField(List<Token> tokens, ref int at)
    {
        List<string> names = [];
        while (true)
        {
            Token name = Next(tokens, at, "a column name");
            if (name.Kind is not (TokenKind.Name or TokenKind.QuotedName))
            {
                throw new FormatException($"Expected a column name at position {name.Position}, not '{name.Text}'.");
            }

            names.Add(name.Text);
            at++;
            if (!IsSymbol(tokens, at, ".") || IsRead(tokens, at + 1))
            {
                break;
            }

            at++;
        }

        FieldExpr column = new ColumnFieldExpr([.. names]);
        List<VariantStep> steps = [];
        while (IsSymbol(tokens, at, "["))
        {
            at++;
            Token step = Next(tokens, at, "a key or an index of the path");
            at++;
            if (step.Kind == TokenKind.Text)
            {
                steps.Add(VariantStep.Of(step.Text));
            }
            else if (step.Kind == TokenKind.Number && int.TryParse(step.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
            {
                steps.Add(VariantStep.Of(index));
            }
            else
            {
                throw new FormatException($"Expected a 'key' or an index at position {step.Position}, not '{step.Text}'.");
            }

            Expect(tokens, ref at, "]");
        }

        if (IsSymbol(tokens, at, ".") && IsRead(tokens, at + 1))
        {
            VariantRead read = Enum.Parse<VariantRead>(tokens[at + 1].Text);
            at += 4;
            return new VariantFieldExpr(column, [.. steps], read);
        }

        return steps.Count == 0 ? column : new UnreadPath(column, [.. steps]);
    }

    /// <summary>Whether the tokens at <paramref name="at"/> are a read of a path: its name, then <c>()</c>.</summary>
    private static bool IsRead(List<Token> tokens, int at) =>
        at + 2 < tokens.Count && tokens[at].Kind == TokenKind.Name
        && tokens[at].Text is "AsInt64" or "AsDouble" or "AsString" or "AsBool" or "AsTimestamp" or "ToInt64" or "ToDouble"
        && IsSymbol(tokens, at + 1, "(") && IsSymbol(tokens, at + 2, ")");

    /// <summary>
    /// <paramref name="field"/> read as the literal it is compared with says, when it is a path written
    /// without a read; any other field as it is.
    /// </summary>
    /// <exception cref="FormatException">A path without a read meets no literal that says what it is read as.</exception>
    private static FieldExpr Read(FieldExpr field, FilterLiteralKind? literal, int position)
    {
        if (field is not UnreadPath path)
        {
            return field;
        }

        VariantRead? read = literal switch
        {
            FilterLiteralKind.Signed or FilterLiteralKind.Unsigned => VariantRead.AsInt64,
            FilterLiteralKind.Float => VariantRead.AsDouble,
            FilterLiteralKind.Bytes => VariantRead.AsString,
            FilterLiteralKind.Bool => VariantRead.AsBool,
            _ => null,
        };

        return read is { } chosen
            ? new VariantFieldExpr(path.Column, path.Steps, chosen)
            : throw new FormatException(
                $"The path '{path.Column.Path}{string.Concat(path.Steps)}' before position {position} meets no literal that says what it is read as: write .AsInt64(), .AsString() or another read after it.");
    }

    /// <summary>A path of a variant column written without a read, until the literal it meets says which.</summary>
    private sealed class UnreadPath(FieldExpr column, VariantStep[] steps) : FieldExpr(column.Segments ?? column.Path.Split('.'))
    {
        internal FieldExpr Column { get; } = column;

        internal VariantStep[] Steps { get; } = steps;
    }

    private static FilterLiteral ParseLiteral(List<Token> tokens, ref int at)
    {
        Token token = Next(tokens, at, "a literal");
        at++;
        switch (token.Kind)
        {
            case TokenKind.Parameter:
                return token.Value;
            case TokenKind.Text:
                return FilterLiteral.From(token.Text);
            case TokenKind.Hex:
                return FilterLiteral.From(Convert.FromHexString(token.Text));
            case TokenKind.Number:
                if (token.Text.AsSpan().IndexOfAny('.', 'e', 'E') < 0)
                {
                    if (long.TryParse(token.Text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long signed))
                    {
                        return FilterLiteral.From(signed);
                    }

                    if (ulong.TryParse(token.Text, NumberStyles.None, CultureInfo.InvariantCulture, out ulong unsigned))
                    {
                        return FilterLiteral.From(unsigned);
                    }
                }

                return FilterLiteral.From(double.Parse(token.Text, NumberStyles.Float, CultureInfo.InvariantCulture));
            case TokenKind.Name when token.Text.Equals("true", StringComparison.OrdinalIgnoreCase):
                return FilterLiteral.From(true);
            case TokenKind.Name when token.Text.Equals("false", StringComparison.OrdinalIgnoreCase):
                return FilterLiteral.From(false);
            case TokenKind.Name when token.Text.Equals("null", StringComparison.OrdinalIgnoreCase):
                return FilterLiteral.Null;
            default:
                throw new FormatException($"Expected a literal at position {token.Position}, not '{token.Text}'.");
        }
    }

    private static bool IsLiteralWord(Token token) =>
        token.Kind == TokenKind.Name && (token.Text.Equals("true", StringComparison.OrdinalIgnoreCase)
            || token.Text.Equals("false", StringComparison.OrdinalIgnoreCase)
            || token.Text.Equals("null", StringComparison.OrdinalIgnoreCase));

    private static bool IsWord(List<Token> tokens, int at, string word) =>
        at < tokens.Count && tokens[at].Kind == TokenKind.Name && tokens[at].Text.Equals(word, StringComparison.OrdinalIgnoreCase);

    private static bool IsSymbol(List<Token> tokens, int at, string symbol) =>
        at < tokens.Count && tokens[at].Kind == TokenKind.Symbol && tokens[at].Text == symbol;

    private static void Expect(List<Token> tokens, ref int at, string symbol)
    {
        if (!IsSymbol(tokens, at, symbol))
        {
            Token found = Next(tokens, at, $"'{symbol}'");
            throw new FormatException($"Expected '{symbol}' at position {found.Position}, not '{found.Text}'.");
        }

        at++;
    }

    private static void ExpectWord(List<Token> tokens, ref int at, string word)
    {
        if (!IsWord(tokens, at, word))
        {
            Token found = Next(tokens, at, $"'{word}'");
            throw new FormatException($"Expected '{word}' at position {found.Position}, not '{found.Text}'.");
        }

        at++;
    }

    private static Token Next(List<Token> tokens, int at, string wanted) =>
        at < tokens.Count ? tokens[at] : throw new FormatException($"The filter ends where {wanted} was expected.");

    private static List<Token> Tokenize(ReadOnlySpan<char> text, IReadOnlyList<FilterLiteral>? parameters)
    {
        List<Token> tokens = [];
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            int start = i;
            if (c == '?' && parameters is not null && i + 1 < text.Length && char.IsDigit(text[i + 1]))
            {
                i++;
                while (i < text.Length && char.IsDigit(text[i]))
                {
                    i++;
                }

                // A marker past the parameters given is the caller's mistake, said as a format error rather than read as
                // a null that keeps no row, and one past an int rather than an overflow.
                if (!int.TryParse(text[(start + 1)..i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int index)
                    || index >= parameters.Count)
                {
                    throw new FormatException($"'{text[start..i]}' at position {start} names no parameter: {parameters.Count} were given.");
                }

                tokens.Add(new Token(TokenKind.Parameter, text[start..i].ToString(), start, parameters[index]));
                continue;
            }
            if (c is '\'' or '"')
            {
                (string value, int end) = Quoted(text, i, c);
                tokens.Add(new Token(c == '\'' ? TokenKind.Text : TokenKind.QuotedName, value, start));
                i = end;
                continue;
            }

            if ((c is 'x' or 'X') && i + 1 < text.Length && text[i + 1] == '\'')
            {
                (string value, int end) = Quoted(text, i + 1, '\'');
                tokens.Add(new Token(TokenKind.Hex, value, start));
                i = end;
                continue;
            }

            if (char.IsDigit(c) || (c is '-' or '+' && i + 1 < text.Length && (char.IsDigit(text[i + 1]) || text[i + 1] == '.')))
            {
                i++;
                while (i < text.Length && (char.IsDigit(text[i]) || text[i] is '.' or 'e' or 'E' || (text[i] is '-' or '+' && text[i - 1] is 'e' or 'E')))
                {
                    i++;
                }

                tokens.Add(new Token(TokenKind.Number, text[start..i].ToString(), start));
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
                {
                    i++;
                }

                tokens.Add(new Token(TokenKind.Name, text[start..i].ToString(), start));
                continue;
            }

            string symbol = i + 1 < text.Length && text.Slice(i, 2) is "<=" or ">=" or "!=" or "<>" or "=="
                ? text.Slice(i, 2).ToString()
                : c.ToString();
            if (symbol.Length == 1 && symbol is not ("=" or "<" or ">" or "(" or ")" or "," or "." or "[" or "]"))
            {
                throw new FormatException($"Unexpected '{c}' at position {i} of the filter.");
            }

            tokens.Add(new Token(TokenKind.Symbol, symbol, start));
            i += symbol.Length;
        }

        return tokens;
    }

    private static (string Value, int End) Quoted(ReadOnlySpan<char> text, int open, char quote)
    {
        StringBuilder value = new StringBuilder();
        int i = open + 1;
        while (i < text.Length)
        {
            if (text[i] == quote)
            {
                if (i + 1 < text.Length && text[i + 1] == quote)
                {
                    value.Append(quote);
                    i += 2;
                    continue;
                }

                return (value.ToString(), i + 1);
            }

            value.Append(text[i]);
            i++;
        }

        throw new FormatException($"The quote opened at position {open} is not closed.");
    }

    private static bool IsIdentifier(string name)
    {
        if (name.Length == 0 || !(char.IsLetter(name[0]) || name[0] == '_'))
        {
            return false;
        }

        foreach (char c in name)
        {
            if (!(char.IsLetterOrDigit(c) || c == '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsKeyword(string name) =>
        name.ToLowerInvariant() is "and" or "or" or "not" or "in" or "is" or "null" or "like" or "escape" or "starts" or "with" or "contains" or "exists" or "true" or "false";

    private enum TokenKind : byte
    {
        Name,
        QuotedName,
        Text,
        Hex,
        Number,
        Symbol,
        Parameter,
    }

    private readonly record struct Token(TokenKind Kind, string Text, int Position, FilterLiteral Value = default);

    /// <summary>
    /// The field the last predicate of <paramref name="text"/> names, for the hole that follows it: its
    /// column path, and when it is a path of a variant column its steps and its read, null when none is written.
    /// </summary>
    /// <param name="text">The filter, up to the hole.</param>
    /// <param name="parameters">What its <c>?N</c> stand for, the holes before this one; null for a text that has none.</param>
    internal static (string[] Names, VariantStep[] Steps, VariantRead? Read)? LastPath(string text, IReadOnlyList<FilterLiteral>? parameters = null)
    {
        List<Token> tokens;
        try
        {
            tokens = Tokenize(text, parameters);
        }
        catch (FormatException)
        {
            return null;
        }

        // Back over the values already given to an `in` list, to the operator, then to the field.
        int at = tokens.Count - 1;
        while (at >= 0 && (tokens[at].Kind is TokenKind.Parameter or TokenKind.Text or TokenKind.Number or TokenKind.Hex
            || (tokens[at].Kind == TokenKind.Symbol && tokens[at].Text is "(" or ",")))
        {
            at--;
        }

        // `has token` is passed as a pair, right before the hole: alone, `has` and `token` are names a column may bear.
        if (at >= 1 && IsWord(tokens, at - 1, "has") && IsWord(tokens, at, "token"))
        {
            at -= 2;
        }

        while (at >= 0 && (tokens[at].Kind == TokenKind.Symbol && tokens[at].Text is "=" or "==" or "!=" or "<>" or "<" or "<=" or ">" or ">="
            || (tokens[at].Kind == TokenKind.Name && IsKeyword(tokens[at].Text))))
        {
            at--;
        }

        // A path's read, `.AsInt64()`, then its steps, `['key']` and `[3]`, back to its column.
        VariantRead? read = null;
        if (at >= 3 && IsSymbol(tokens, at, ")") && IsSymbol(tokens, at - 3, ".") && IsRead(tokens, at - 2))
        {
            read = Enum.Parse<VariantRead>(tokens[at - 2].Text);
            at -= 4;
        }

        List<VariantStep> steps = [];
        while (at >= 2 && IsSymbol(tokens, at, "]") && IsSymbol(tokens, at - 2, "["))
        {
            Token step = tokens[at - 1];
            if (step.Kind == TokenKind.Text)
            {
                steps.Insert(0, VariantStep.Of(step.Text));
            }
            else if (step.Kind == TokenKind.Number && int.TryParse(step.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
            {
                steps.Insert(0, VariantStep.Of(index));
            }
            else
            {
                return null;
            }

            at -= 3;
        }

        if (at < 0 || tokens[at].Kind is not (TokenKind.Name or TokenKind.QuotedName))
        {
            return null;
        }

        List<string> names = [tokens[at].Text];
        while (at >= 2 && tokens[at - 1].Kind == TokenKind.Symbol && tokens[at - 1].Text == "." && tokens[at - 2].Kind is TokenKind.Name or TokenKind.QuotedName)
        {
            names.Insert(0, tokens[at - 2].Text);
            at -= 2;
        }

        return ([.. names], [.. steps], read);
    }
}
