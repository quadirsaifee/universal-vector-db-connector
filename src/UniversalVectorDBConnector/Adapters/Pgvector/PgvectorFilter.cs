using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using UniversalVectorDBConnector.Core;

namespace UniversalVectorDBConnector.Adapters.Pgvector
{
    /// <summary>
    /// Translates the portable filter into a PostgreSQL jsonpath predicate over the metadata column,
    /// used as <c>metadata @@ @filter::jsonpath</c>. The jsonpath text is always sent as a query parameter,
    /// never concatenated into SQL. Field names and values are escaped as JSON string literals.
    /// Lax mode matches any element of a list field, like the other providers.
    /// </summary>
    internal static class PgvectorFilter
    {
        private const int MaxListValues = 10000;

        /// <summary>Returns the jsonpath predicate, or null for an empty filter.</summary>
        public static string? Build(JsonObject? portable)
        {
            return portable == null ? null : Translate(portable);
        }

        public static string Translate(JsonObject portable)
        {
            var clauses = new List<string>();
            foreach (var (key, value) in portable)
            {
                switch (key)
                {
                    case "$and":
                        clauses.Add(Join(SubFilters(key, value), " && "));
                        break;
                    case "$or":
                        clauses.Add(Join(SubFilters(key, value), " || "));
                        break;
                    case "$not":
                        if (value is not JsonObject notObj || notObj.Count == 0)
                        {
                            throw VdbException.Invalid("$not must contain a filter object.");
                        }
                        clauses.Add("!(" + Translate(notObj) + ")");
                        break;
                    default:
                        if (key.StartsWith('$'))
                        {
                            throw new VdbException(ErrorCodes.Unsupported, $"Filter operator {key} is not supported here.");
                        }
                        clauses.AddRange(FieldConditions(key, value));
                        break;
                }
            }
            if (clauses.Count == 0)
            {
                throw VdbException.Invalid("A filter object cannot be empty.");
            }
            return Join(clauses, " && ");
        }

        private static List<string> SubFilters(string op, JsonNode? value)
        {
            if (value is not JsonArray arr || arr.Count == 0)
            {
                throw VdbException.Invalid($"{op} must be a non-empty array of filter objects.");
            }
            var result = new List<string>();
            foreach (var item in arr)
            {
                if (item is not JsonObject o)
                {
                    throw VdbException.Invalid($"Every item in {op} must be a filter object.");
                }
                result.Add(Translate(o));
            }
            return result;
        }

        private static IEnumerable<string> FieldConditions(string field, JsonNode? value)
        {
            var path = Path(field);
            // Shorthand: {"field": value} means $eq.
            if (value is not JsonObject ops)
            {
                yield return $"{path} == {Scalar(field, "$eq", value)}";
                yield break;
            }
            if (ops.Count == 0)
            {
                throw VdbException.Invalid($"The condition on '{field}' is empty.");
            }

            foreach (var (op, operand) in ops)
            {
                switch (op)
                {
                    case "$eq":
                        yield return $"{path} == {Scalar(field, op, operand)}";
                        break;
                    case "$ne":
                        yield return $"!({path} == {Scalar(field, op, operand)})";
                        break;
                    case "$gt":
                    case "$gte":
                    case "$lt":
                    case "$lte":
                        // Numbers compare as numbers; text (e.g. ISO dates) compares as text.
                        if (!IsNumber(operand) && !IsString(operand))
                        {
                            throw VdbException.Invalid($"{op} on '{field}' needs a number or a text value such as an ISO date.");
                        }
                        var symbol = op switch { "$gt" => ">", "$gte" => ">=", "$lt" => "<", _ => "<=" };
                        yield return $"{path} {symbol} {Literal(operand!)}";
                        break;
                    case "$in":
                    case "$nin":
                        if (operand is not JsonArray list || list.Count == 0)
                        {
                            throw VdbException.Invalid($"{op} on '{field}' needs a non-empty array.");
                        }
                        if (list.Count > MaxListValues)
                        {
                            throw VdbException.Invalid($"{op} on '{field}' can hold at most {MaxListValues} values.");
                        }
                        var any = Join(list.Select(item => $"{path} == {Scalar(field, op, item)}").ToList(), " || ");
                        yield return op == "$in" ? any : "!(" + any + ")";
                        break;
                    case "$exists":
                        if (operand is not JsonValue ev || !ev.TryGetValue<bool>(out var exists))
                        {
                            throw VdbException.Invalid($"$exists on '{field}' needs true or false.");
                        }
                        yield return exists ? $"exists({path})" : $"!(exists({path}))";
                        break;
                    default:
                        throw new VdbException(ErrorCodes.Unsupported, $"Filter operator {op} is not supported.");
                }
            }
        }

        private static string Join(List<string> parts, string op)
        {
            return parts.Count == 1 ? parts[0] : "(" + string.Join(op, parts) + ")";
        }

        /// <summary>A top-level key as a jsonpath member accessor, e.g. $."year".</summary>
        internal static string Path(string field) => "$." + JsonSerializer.Serialize(field);

        private static string Scalar(string field, string op, JsonNode? operand)
        {
            if (IsString(operand) || IsNumber(operand) || IsBool(operand))
            {
                return Literal(operand!);
            }
            if (operand is JsonArray)
            {
                throw VdbException.Invalid($"{op} on '{field}' needs a single value. Use $in to match a list.");
            }
            throw VdbException.Invalid($"{op} on '{field}' needs text, a number or true/false.");
        }

        private static string Literal(JsonNode operand)
        {
            if (IsNumber(operand))
            {
                // Normalize to plain invariant digits that jsonpath accepts.
                try
                {
                    return operand.GetValue<decimal>().ToString(CultureInfo.InvariantCulture);
                }
                catch (Exception ex) when (ex is FormatException or OverflowException or InvalidOperationException)
                {
                    throw VdbException.Invalid($"The number {operand.ToJsonString()} is out of range for filters.");
                }
            }
            return operand.ToJsonString(); // JSON string or true/false; valid jsonpath literals
        }

        private static bool IsString(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.String;
        private static bool IsBool(JsonNode? n) => n is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False;
        private static bool IsNumber(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.Number;
    }
}
