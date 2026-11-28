using FluentAssertions;
using ProcuLink.Core.Documents;
using Xunit;

namespace ProcuLink.Api.Tests.Documents;

public class FlowVersionDiffTests
{
    private static readonly Guid Kept = Guid.NewGuid(), Gone = Guid.NewGuid(), Fresh = Guid.NewGuid();

    private static FlowSnapshotOutput Out(Guid id, string name, string template = "{}", string? when = null, string? standard = null) =>
        new(id, name, "json", template, null, null, when, null, null, standard);

    [Fact]
    public void Names_each_kind_of_change_and_calls_version_one_the_first()
    {
        var prev = new FlowSnapshot(new FlowFieldList(
            [new("total", "Total", "number", null, false), new("ref", "Ref", "text", null, false), new("old", "Old", "text", null, false)],
            [new("lines", "Lines", [new("qty", "Qty", "number", null, false)])]), true,
            [Out(Kept, "Invoice file"), Out(Gone, "Old file")]);
        var cur = new FlowSnapshot(new FlowFieldList(
            [new("total", "Total", "number", "total_gross", false, new FieldCheck("range", Min: "0")), new("ref", "Reference", "text", null, false),
             new("new", "New", "text", null, true)],
            [new("lines", "Items", [new("qty", "Qty", "number", null, false, new FieldCheck("required"))])]), true,
            [Out(Kept, "Invoice file", """{"a":1}""", """{"if":"x"}"""), Out(Fresh, "UBL", standard: "ubl-2-1-order")]);

        FlowVersionDiff.Between(null, cur).Should().BeEquivalentTo([new FlowVersionChange("version", "first", [])]);
        FlowVersionDiff.Between(prev, cur).Select(c => $"{c.Section}.{c.Action}:{string.Join(",", c.Names)}").Should().Equal(
            "value.added:New", "value.removed:Old", "value.renamed:Reference", "value.meaning:Total", "check.added:Total,Qty",
            "table.renamed:Items", "standard.added:ubl-2-1-order", "output.removed:Old file", "output.contents:Invoice file", "output.when:Invoice file");
        FlowVersionDiff.Between(cur, cur).Should().BeEmpty();
    }
}
