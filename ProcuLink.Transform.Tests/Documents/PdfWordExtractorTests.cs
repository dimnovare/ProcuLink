using ProcuLink.Core.Documents;
using FluentAssertions;
using ProcuLink.Transform.Parsing;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace ProcuLink.Transform.Tests.Documents;

public class PdfWordExtractorTests
{
    [Fact]
    public void Extract_returns_words_with_top_left_normalised_boxes()
    {
        QuestPDF.Settings.License = LicenseType.Community;
        var pdf = Document.Create(c =>
        {
            c.Page(p =>
            {
                p.Size(PageSizes.A4);
                p.Margin(40);
                p.Content().Text("Invoice No. 4471");
            });
            c.Page(p =>
            {
                p.Size(PageSizes.A4);
                p.Margin(40);
                p.Content().AlignBottom().Text("Total 2,380.00");
            });
        }).GeneratePdf();

        var result = PdfWordExtractor.Extract(pdf);

        result.PageCount.Should().Be(2);
        var first = result.Words.Single(w => w.Text == "4471");
        first.Page.Should().Be(1);
        first.Box.Y.Should().BeLessThan(0.3);
        var second = result.Words.Single(w => w.Text == "2,380.00");
        second.Page.Should().Be(2);
        second.Box.Y.Should().BeGreaterThan(0.6);
        result.Words.Should().OnlyContain(w =>
            w.Box.X >= 0 && w.Box.Y >= 0 && w.Box.Width <= 1 && w.Box.Height <= 1
            && w.Box.X + w.Box.Width <= 1.0001 && w.Box.Y + w.Box.Height <= 1.0001);
        result.Text.Should().Contain("=== Page 2 ===").And.Contain("Invoice No. 4471");
    }

    [Fact]
    public void Page_texts_join_to_the_whole_text_and_a_page_without_words_is_only_its_header()
    {
        var result = PdfWordExtractor.Extract(ThreePagesWithABlankMiddle());

        result.PageTexts.Should().HaveCount(3);
        string.Concat(result.PageTexts).Should().Be(result.Text);
        result.PageTexts[1].Should().Be("=== Page 2 ===\n");
        result.PageTexts[2].Should().StartWith("=== Page 3 ===\n").And.Contain("2,380.00");
    }

    private static byte[] ThreePagesWithABlankMiddle()
    {
        QuestPDF.Settings.License = LicenseType.Community;
        return Document.Create(c =>
        {
            c.Page(p => { p.Size(PageSizes.A4); p.Margin(40); p.Content().Text("Invoice No. 4471"); });
            c.Page(p => { p.Size(PageSizes.A4); p.Content().Width(200).Height(200).Background(Colors.Grey.Medium); });
            c.Page(p => { p.Size(PageSizes.A4); p.Margin(40); p.Content().Text("Total 2,380.00"); });
        }).GeneratePdf();
    }

    [Fact]
    public void Words_on_one_line_with_uneven_baselines_read_left_to_right()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(595, 842);
        page.AddText("Acme", 12, new PdfPoint(50, 699), font);
        page.AddText("Total", 12, new PdfPoint(50, 600), font);
        page.AddText("Parts", 12, new PdfPoint(120, 701), font);
        page.AddText("Sum", 12, new PdfPoint(120, 600), font);

        var result = PdfWordExtractor.Extract(builder.Build());

        result.Words.Select(w => w.Text).Should().Equal("Acme", "Parts", "Total", "Sum");
        result.Text.Should().Contain("Acme Parts").And.Contain("Total Sum");
    }

    [Fact]
    public void Utf8_stored_as_windows_1252_is_repaired_in_both_text_and_words()
    {
        QuestPDF.Settings.License = LicenseType.Community;
        var pdf = Document.Create(c => c.Page(p => { p.Size(PageSizes.A4); p.Margin(40); p.Content().Text("fÃ¼r"); })).GeneratePdf();

        var result = PdfWordExtractor.Extract(pdf);

        result.Words.Select(w => w.Text).Should().Equal("für");
        result.Text.Should().Contain("für").And.NotContain("Ã");
    }
    [Fact]
    public void Pages_past_the_read_limit_are_counted_but_never_parsed()
    {
        // The last page cannot be parsed (it uses a font it never declares), so a page count or
        // extraction that touched it would throw.
        var pages = ReadLimits.MaxPages + 1;
        var pdf = HandWrittenPdf(pages, lastContent: "BT /F1 12 Tf (x) Tj ET");
        FluentActions.Invoking(() => UglyToad.PdfPig.PdfDocument.Open(pdf).GetPage(pages)).Should().Throw<Exception>();

        PdfWordExtractor.CountPages(pdf).Should().Be(pages);
        var result = PdfWordExtractor.Extract(pdf);
        result.PageCount.Should().Be(pages);
        result.PageTexts.Should().HaveCount(ReadLimits.MaxPages);
    }

    private static byte[] HandWrittenPdf(int pages, string lastContent)
    {
        var objects = new List<string> { "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Count {pages} /Kids [{string.Join(" ", Enumerable.Range(0, pages).Select(i => $"{3 + 2 * i} 0 R"))}] >>" };
        for (var i = 0; i < pages; i++)
        {
            var content = i == pages - 1 ? lastContent : "";
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Resources << >> /Contents {4 + 2 * i} 0 R >>");
            objects.Add($"<< /Length {content.Length} >>\nstream\n{content}\nendstream");
        }
        var sb = new System.Text.StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Count; i++) { offsets.Add(sb.Length); sb.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n"); }
        var xref = sb.Length;
        sb.Append($"xref\n0 {objects.Count + 1}\n0000000000 65535 f\r\n");
        foreach (var o in offsets) sb.Append($"{o:D10} 00000 n\r\n");
        sb.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF");
        return System.Text.Encoding.ASCII.GetBytes(sb.ToString());
    }
}
