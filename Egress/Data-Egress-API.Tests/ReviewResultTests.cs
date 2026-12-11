using Data_Egress_UI.Helpers;
using Xunit;

namespace Data_Egress_API.Tests;

/// <summary>What the reviewer sees of a hospital's result: its values as labelled rows, and its ACRO tables with small cells flagged.</summary>
public class ReviewResultTests
{
    private const string Document = """
        {"schemaVersion": 1, "taskId": "t", "tre": "hospital-c",
         "result": {"kind": "analysis", "n": 644,
           "value": {"n": 644, "bands": {"<7%": {"people": 213, "admitted": 23}}, "ratio": 2.9, "note": null},
           "acro": {"tables": [{"method": "pivot_table", "statistic": "count", "rows": ["amputation", "cardiovascular"],
                                "columns": ["age"], "count": [[2], [26]]},
                               {"method": "crosstab", "statistic": "mean", "rows": ["F", "M"], "columns": ["north"],
                                "count": [[12], [0]], "sum": [[600.0], [0.0]]}]}}}
        """;

    [Fact]
    public void A_result_is_shown_as_labelled_values_and_tables_with_small_cells_flagged()
    {
        var view = ReviewResult.Read(Document)!;

        Assert.Equal(new[] { ("n", "644"), ("bands › <7% › people", "213"), ("bands › <7% › admitted", "23"), ("ratio", "2.9"), ("note", "—") },
            view.Values.Select(v => (v.Label, v.Value)));
        Assert.Equal(2, view.Tables.Count);

        var counts = view.Tables[0];
        Assert.Equal("count", counts.Statistic);
        Assert.Equal(new[] { "amputation", "cardiovascular" }, counts.Rows);
        Assert.Equal(new[] { ("2", true), ("26", false) }, counts.Cells.Select(row => (row[0].Text, row[0].Small)));

        // A mean shows the mean, judged small by its count; an empty cell is not small.
        var means = view.Tables[1];
        Assert.Equal(new[] { ("50", false), ("—", false) }, means.Cells.Select(row => (row[0].Text, row[0].Small)));
        Assert.Equal(1, view.SmallCells);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("{\"result\": 3}")]
    public void A_result_that_cannot_be_read_gives_nothing(string? raw) => Assert.Null(ReviewResult.Read(raw));
}
