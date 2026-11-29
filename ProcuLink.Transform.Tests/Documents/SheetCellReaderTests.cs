using System.Text;
using ClosedXML.Excel;
using FluentAssertions;
using ProcuLink.Transform.Documents;
using ProcuLink.Transform.Parsing;

namespace ProcuLink.Transform.Tests.Documents;

public class SheetCellReaderTests
{
    [Fact]
    public void Sparse_xlsx_row_and_semicolon_csv_keep_columns()
    {
        using var xlsx = new MemoryStream();
        using (var wb = new XLWorkbook())
        {
            var ws = wb.AddWorksheet("Sheet1");
            ws.Cell(2, 1).Value = "Bolt";
            ws.Cell(2, 2).Value = 10;
            ws.Cell(2, 4).Value = 2.5;
            wb.SaveAs(xlsx);
        }
        xlsx.Position = 0;
        var sheet = SheetCellReader.Read(xlsx, ".xlsx");

        SheetCellReader.ToText(sheet).Should().Be("Bolt | 10 |  | 2.5");
        ValueLocator.LocateInCells("2.5", sheet)!.Address.Should().Be("cell:r2c4");

        var csv = SheetCellReader.Read(new MemoryStream(Encoding.UTF8.GetBytes("Item;Qty;Discount;Price\nBolt;10;;2,50\n")), ".csv");
        SheetCellReader.ToText(csv).Should().Be("Item | Qty | Discount | Price\nBolt | 10 |  | 2,50");
        ValueLocator.LocateInCells("2,50", csv)!.Address.Should().Be("cell:r2c4");

        // A far-right cell on many rows stops at the cap plus one row instead of building every row.
        var far = Enumerable.Range(1, 200).Select(r => new SheetCell(r, 16384, "x")).ToList();
        SheetCellReader.ToText(far, 1000).Length.Should().BeLessThan(1000 + 16384 * 3 + 2);
    }
    [Fact]
    public void Xlsx_with_a_part_that_unpacks_past_the_limit_is_refused_without_inflating_it()
    {
        var ms = new MemoryStream();
        using (var book = new XLWorkbook()) { book.AddWorksheet("S").Cell(1, 1).Value = "a"; book.SaveAs(ms); }
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Update, leaveOpen: true))
        using (var part = zip.CreateEntry("xl/media/filler.bin").Open())
        {
            var chunk = new byte[1024 * 1024];
            for (var i = 0; i <= XlsxCompressionFallback.MaxEntryBytes / chunk.Length; i++) part.Write(chunk);
        }
        var bytes = ms.ToArray();
        bytes.Length.Should().BeLessThan(1024 * 1024);

        var before = GC.GetAllocatedBytesForCurrentThread();
        FluentActions.Invoking(() => SheetCellReader.Read(new MemoryStream(bytes), ".xlsx"))
            .Should().Throw<InvalidDataException>().WithMessage("*read limit*");
        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(16 * 1024 * 1024);
    }
}
