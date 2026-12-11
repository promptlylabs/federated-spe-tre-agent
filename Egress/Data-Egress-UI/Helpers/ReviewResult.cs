using System.Globalization;
using System.Text.Json;

namespace Data_Egress_UI.Helpers
{
    /// <summary>One cell of an ACRO table as the reviewer sees it; Small when it describes fewer people than the minimum.</summary>
    public sealed record ReviewCell(string Text, bool Small);

    /// <summary>An ACRO table from the result: its statistic, labels and cells.</summary>
    public sealed record ReviewTable(string Method, string Statistic, IReadOnlyList<string> Rows, IReadOnlyList<string> Columns,
        IReadOnlyList<IReadOnlyList<ReviewCell>> Cells);

    /// <summary>A value the code returned, with its path as the label (nested keys joined by "›").</summary>
    public sealed record ReviewValue(string Label, string Value);

    /// <summary>
    /// A hospital's result as the reviewer reads it: the values the code returned, and its ACRO tables with every cell below the
    /// minimum flagged. Small cells are withheld after pooling, at the orchestrator; a hospital may still refuse to release one.
    /// </summary>
    public sealed class ReviewResult
    {
        /// <summary>The research environment's ACRO safe threshold: a cell describing fewer people is flagged.</summary>
        public const int SmallCellMinimum = 10;

        private const int MaxValues = 200;

        public IReadOnlyList<ReviewValue> Values { get; private init; } = [];
        public IReadOnlyList<ReviewTable> Tables { get; private init; } = [];
        public int SmallCells => Tables.Sum(t => t.Cells.Sum(row => row.Count(c => c.Small)));

        /// <summary>The result document's values and tables, or null when it can't be read (the page then shows the raw text).</summary>
        public static ReviewResult? Read(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            JsonElement root;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                root = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                return null;
            }

            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                return null;

            var values = new List<ReviewValue>();
            if (result.TryGetProperty("value", out var value)) Flatten(value, null, values);

            var tables = new List<ReviewTable>();
            if (result.TryGetProperty("acro", out var acro) && acro.ValueKind == JsonValueKind.Object
                && acro.TryGetProperty("tables", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var table in list.EnumerateArray())
                {
                    if (ReadTable(table) is { } read) tables.Add(read);
                }
            }

            return new ReviewResult { Values = values, Tables = tables };
        }

        private static void Flatten(JsonElement element, string? path, List<ReviewValue> into)
        {
            if (into.Count >= MaxValues) return;
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    Flatten(property.Value, path == null ? property.Name : $"{path} › {property.Name}", into);
                }
                return;
            }

            var text = element.ValueKind switch
            {
                JsonValueKind.Null => "—",
                JsonValueKind.String => element.GetString() ?? "",
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => element.GetRawText()
            };
            into.Add(new ReviewValue(path ?? "value", text));
        }

        private static ReviewTable? ReadTable(JsonElement table)
        {
            if (table.ValueKind != JsonValueKind.Object) return null;
            var rows = Labels(table, "rows");
            var columns = Labels(table, "columns");
            var counts = Matrix(table, "count");
            if (rows == null || columns == null || counts == null || counts.Count != rows.Count) return null;
            var statistic = Text(table, "statistic") ?? "count";
            var sums = Matrix(table, "sum");

            var cells = new List<IReadOnlyList<ReviewCell>>();
            for (var r = 0; r < counts.Count; r++)
            {
                var row = new List<ReviewCell>();
                for (var c = 0; c < counts[r].Count; c++)
                {
                    var count = counts[r][c];
                    var sum = sums != null && r < sums.Count && c < sums[r].Count ? sums[r][c] : (double?)null;
                    var text = statistic switch
                    {
                        "mean" => count > 0 && sum != null ? Number(sum.Value / count) : "—",
                        "sum" => sum != null ? Number(sum.Value) : "—",
                        _ => Number(count)
                    };
                    row.Add(new ReviewCell(text, count > 0 && count < SmallCellMinimum));
                }
                cells.Add(row);
            }

            return new ReviewTable(Text(table, "method") ?? "", statistic, rows, columns, cells);
        }

        private static string Number(double value) => Math.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);

        private static string? Text(JsonElement o, string name) =>
            o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static List<string>? Labels(JsonElement o, string name) =>
            o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                ? v.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : x.GetRawText()).ToList()
                : null;

        private static List<List<double>>? Matrix(JsonElement o, string name)
        {
            if (!o.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array) return null;
            var matrix = new List<List<double>>();
            foreach (var row in v.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Array) return null;
                var cells = new List<double>();
                foreach (var cell in row.EnumerateArray())
                {
                    if (cell.ValueKind != JsonValueKind.Number) return null;
                    cells.Add(cell.GetDouble());
                }
                matrix.Add(cells);
            }
            return matrix;
        }
    }
}
