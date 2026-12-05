using System.Xml.Linq;
using Lokad.OoxPdf.Diagnostics;
using Lokad.OoxPdf.Docx;
using Lokad.OoxPdf.Ooxml;

namespace Lokad.OoxPdf.Tests;

internal static class DocxCachedComplexFieldTests
{
    private const string Begin = "<w:r><w:fldChar w:fldCharType=\"begin\"/></w:r>";
    private const string Separate = "<w:r><w:fldChar w:fldCharType=\"separate\"/></w:r>";
    private const string End = "<w:r><w:fldChar w:fldCharType=\"end\"/></w:r>";
    private static string Text(string text) => "<w:r><w:t xml:space=\"preserve\">" + Escape(text) + "</w:t></w:r>";
    private static string Code(string text) => "<w:r><w:instrText xml:space=\"preserve\">" + Escape(text) + "</w:instrText></w:r>";
    private static string Escape(string text) => System.Security.SecurityElement.Escape(text)!;
    private static string Field(string code, string result) => Begin + Code(code) + Separate + result + End;
    private static string Paragraph(string xml) => "<w:p>" + xml + "</w:p>";
    private static string Display(DocxDocument doc) => string.Join("|", doc.Paragraphs.Select(p => string.Concat(p.Runs.Select(r => r.Text))));

    public static void DocxCachedComplexCommonFieldsRenderTheirStoredTextAndFormatting()
    {
        string[] codes = ["TOC \\o \"1-3\"", "REF bookmark", "HYPERLINK \"https://example.org/path\"", "DATE \\@ \"yyyy-MM-dd\"", "SEQ Figure", "PAGE \\* ROMAN", "NUMPAGES \\* ALPHABETIC"];
        string[] values = ["Chapter one 9", "Cross-reference", "Link label", "2026-12-04", "Figure 17", "XLII", "Z"];
        string body = string.Concat(codes.Select((code, i) => Paragraph(Field(code,
            "<w:r><w:rPr><w:b/><w:color w:val=\"336699\"/></w:rPr><w:t>" + Escape(values[i]) + "</w:t></w:r>"))));
        var (doc, diagnostics, _) = Read(body);
        TestAssert.Equal(string.Join('|', values), Display(doc));
        TestAssert.True(doc.Paragraphs.All(p => p.Runs.Single().Bold && p.Runs.Single().ColorHex == "336699"), "Cached result run formatting must survive.");
        TestAssert.True(doc.Paragraphs.SelectMany(p => p.FieldReferences).All(f => f.HasCachedResult && f.RendersCachedResult && !f.UsesPlaceholder), "Cached fields must own their displayed results.");
        NoFieldRisk(diagnostics);
    }

    public static void DocxNestedInstructionFieldsNeverLeakTheirCachedText()
    {
        string nested = Begin + Code(" IF ") + Field("REF condition", Text("HIDDEN-CONDITION")) +
            Code(" = \"yes\" \"accepted\" \"declined\" ") + Text("HIDDEN-INSTRUCTION-TEXT") +
            Separate + Text("accepted") + End;
        var (doc, diagnostics, path) = Read(Paragraph(Text("Before ") + nested + Text(" After")));
        TestAssert.Equal("Before accepted After", Display(doc));
        NoFieldRisk(diagnostics);
        var pages = new DocxRenderer(new PortableRenderingTests.PinnedResolver(), OoxPdfDocxMarkupMode.Final, OoxPdfDocxMarkupGeometryMode.PreserveDocumentLayout).RenderBlankPages(doc, null, default).ToArray();
        string painted = string.Concat(pages.SelectMany(page => DocxCommentsTests.ReadEmbeddedGlyphTextShows(page)).Select(show => show.Text));
        TestAssert.Contains("accepted", painted);
        TestAssert.DoesNotContain("HIDDEN", painted);
        TestAssert.True(File.ReadAllBytes(path).Length > 0, "Original package must remain available.");
    }

    public static void DocxNestedInstructionWithoutOuterResultStillDiagnoses()
    {
        var (_, diagnostics, _) = Read(Paragraph(Begin + Code(" IF ") + Field("REF target", Text("value")) + End));
        TestAssert.True(diagnostics.Any(d => d.Id == "DOCX_UNSUPPORTED_COMPLEX_FIELD"), "No outer cache must retain fallback.");
        (_, diagnostics, _) = Read(Paragraph(Begin + Code("PAGE \\* ROMAN") + End));
        TestAssert.True(diagnostics.Any(d => d.Id == "DOCX_UNSUPPORTED_COMPLEX_FIELD"), "Unsupported uncached number picture must retain fallback.");
    }

    public static void DocxComplexInstructionsAndResultsCrossParagraphs()
    {
        string body = Paragraph(Begin + Code(" TO")) + Paragraph(Code("C \\o \"1-3\" ") + Text("HIDDEN-CODE") + Separate + Text("Entry one")) +
            Paragraph(Text("Entry two") + End + Text(" after"));
        var (doc, diagnostics, _) = Read(body);
        TestAssert.True(Display(doc).EndsWith("Entry one|Entry two after", StringComparison.Ordinal), "Multi-paragraph TOC result must retain paragraph flow.");
        TestAssert.DoesNotContain("HIDDEN", Display(doc));
        NoFieldRisk(diagnostics);
        var final = doc.Paragraphs.Last().FieldReferences.Single();
        TestAssert.True(final.HasSeparate && final.HasCachedResult && final.RendersCachedResult, "Continuation must retain cached field ownership.");
        TestAssert.Equal("Entry two".Length, final.TextLength);
    }

    public static void DocxComplexHyperlinkAndReferenceFieldsProduceNavigation()
    {
        string body = Paragraph("<w:bookmarkStart w:id=\"1\" w:name=\"Target\"/>" + Text("Target ") + "<w:bookmarkEnd w:id=\"1\"/>" +
            Field("HYPERLINK \"https://example.org/a?q=1\" \\o \"Tooltip\"", Text("External")) +
            Field("REF Target \\h", Text("Internal")));
        var (doc, diagnostics, _) = Read(body);
        NoFieldRisk(diagnostics);
        var links = doc.Paragraphs.Single().Hyperlinks;
        TestAssert.Equal(2, links.Count);
        TestAssert.Equal("https://example.org/a?q=1", links[0].Target);
        TestAssert.Equal("Tooltip", links[0].Tooltip);
        TestAssert.Equal("Target", links[1].Anchor);
        var pages = new DocxRenderer(new PortableRenderingTests.PinnedResolver(), OoxPdfDocxMarkupMode.Final, OoxPdfDocxMarkupGeometryMode.PreserveDocumentLayout).RenderBlankPages(doc, null, default).ToArray();
        TestAssert.True(pages.SelectMany(p => p.Annotations).Any(a => a.Uri == "https://example.org/a?q=1"), "Cached hyperlink must produce a PDF annotation.");
    }

    public static void DocxCachedFieldPreservesNestedResultsAndEmptyResults()
    {
        var (doc, diagnostics, _) = Read(Paragraph(Field("TOC", Text("Entry ") + Field("REF target", Text("nested")) + Text(" end")) +
            Field("SEQ intentionallyBlank", "") + Text(" after")));
        TestAssert.Equal("Entry nested end after", Display(doc));
        NoFieldRisk(diagnostics);
        TestAssert.Equal(3, doc.Paragraphs.Single().FieldReferences.Count);
    }

    public static void DocxCachedFieldResultsPreserveTabsAndLineBreaks()
    {
        var (doc, diagnostics, _) = Read(Paragraph(Field("TOC",
            "<w:r><w:t>Entry</w:t><w:tab/><w:t>9</w:t><w:br/><w:t>next</w:t></w:r>")));
        TestAssert.Equal("Entry\t9\nnext", Display(doc));
        NoFieldRisk(diagnostics);
    }

    public static void DocxComplexPageCountersRemainDynamicWithoutPresentationSwitches()
    {
        var (doc, diagnostics, _) = Read(Paragraph(Begin + Code("PA") + Code("GE") + Separate + Text("99") + End +
            Text("/") + Field("NUMPAGES", Text("99"))));
        TestAssert.Equal("{PAGE}/{NUMPAGES}", Display(doc));
        NoFieldRisk(diagnostics);
        var pages = new DocxRenderer(new PortableRenderingTests.PinnedResolver(), OoxPdfDocxMarkupMode.Final, OoxPdfDocxMarkupGeometryMode.PreserveDocumentLayout).RenderBlankPages(doc, null, default).ToArray();
        string painted = string.Concat(pages.SelectMany(page => DocxCommentsTests.ReadEmbeddedGlyphTextShows(page)).Select(show => show.Text));
        TestAssert.Contains("1/1", painted);
        TestAssert.DoesNotContain("99", painted);
    }

    // Word's "Page X of Y" building block writes `PAGE  \* Arabic  \* MERGEFORMAT`. Arabic is the
    // default number format, so these counters must follow the output pagination; freezing
    // their cached text printed "Page 1 of 9" on every page of a 15-page production document.
    public static void DocxComplexPageCountersWithDefaultFormatSwitchesRemainDynamic()
    {
        string[] codes =
        [
            "PAGE  \\* Arabic  \\* MERGEFORMAT", "NUMPAGES  \\* Arabic  \\* MERGEFORMAT", " PAGE \\* MERGEFORMAT \\* arabic ",
            "page \\*Arabic", "NUMPAGES \\* CHARFORMAT \\* ARABIC", "PAGE \\* MergeFormat", "NUMPAGES\t\\*\tArabic"
        ];
        foreach (string code in codes)
        {
            var (doc, diagnostics, _) = Read(Paragraph(Field(code, Text("9"))));
            string expected = code.TrimStart().StartsWith("PAGE", StringComparison.OrdinalIgnoreCase) ? "{PAGE}" : "{NUMPAGES}";
            TestAssert.Equal(expected, Display(doc));
            NoFieldRisk(diagnostics);
        }
    }

    public static void DocxHeaderPageXOfYWithArabicSwitchesPaintsEachPage()
    {
        string header = Paragraph(Text("Page ") + Field("PAGE  \\* Arabic  \\* MERGEFORMAT", Text("1")) +
            Text(" of ") + Field("NUMPAGES  \\* Arabic  \\* MERGEFORMAT", Text("9")));
        string body = Paragraph(Text("First")) + Paragraph("<w:r><w:br w:type=\"page\"/></w:r>" + Text("Second"));
        var (doc, diagnostics, _) = Read(body, header);
        NoFieldRisk(diagnostics);
        var pages = new DocxRenderer(new PortableRenderingTests.PinnedResolver(), OoxPdfDocxMarkupMode.Final, OoxPdfDocxMarkupGeometryMode.PreserveDocumentLayout).RenderBlankPages(doc, null, default).ToArray();
        TestAssert.Equal(2, pages.Length);
        string[] painted = pages.Select(page => string.Concat(DocxCommentsTests.ReadEmbeddedGlyphTextShows(page).Select(show => show.Text))).ToArray();
        TestAssert.Contains("Page 1 of 2", painted[0]);
        TestAssert.Contains("Page 2 of 2", painted[1]);
        TestAssert.DoesNotContain("of 9", string.Concat(painted));
    }

    public static void DocxComplexPageCountersWithCustomFormatsKeepCachedText()
    {
        foreach (var (code, cached) in new[] { ("PAGE \\* ROMAN \\* MERGEFORMAT", "IV"), ("PAGE \\* Arabic \\* roman", "iv"), ("NUMPAGES \\# \"00\"", "09"), ("PAGE \\* ArabicDash", "- 4 -") })
        {
            var (doc, diagnostics, _) = Read(Paragraph(Field(code, Text(cached))));
            TestAssert.Equal(cached, Display(doc));
            NoFieldRisk(diagnostics);
        }
    }

    public static void DocxMalformedAndUncachedComplexFieldsRetainFallback()
    {
        foreach (string content in new[] { Begin + Code("DATE") + End, End, Separate, Code("SEQ Figure") })
        {
            var (_, diagnostics, _) = Read(Paragraph(content));
            TestAssert.True(diagnostics.Any(d => d.Id == "DOCX_UNSUPPORTED_COMPLEX_FIELD"), "Missing cache or malformed field must not silently succeed.");
        }
    }

    public static void DocxComplexFieldsCrossingManualBreaksKeepFallback()
    {
        var (_, diagnostics, _) = Read(Paragraph(Begin + Code("PAGE \\* ROMAN") +
            "<w:r><w:br w:type=\"page\"/></w:r>" + Separate + Text("IV") + End));
        TestAssert.True(diagnostics.Any(d => d.Id == "DOCX_UNSUPPORTED_COMPLEX_FIELD"),
            "Manual-break fragments must not claim faithful field ownership until the splitter supports it.");
    }

    public static void DocxComplexFieldsInTableCellsAndHeaderStoriesUseCachedResults()
    {
        string cell = Field("DATE", Text("Cached date"));
        string body = "<w:tbl><w:tblPr/><w:tblGrid><w:gridCol w:w=\"3000\"/></w:tblGrid><w:tr><w:tc><w:tcPr/>" + Paragraph(cell) + "</w:tc></w:tr></w:tbl>";
        var (doc, diagnostics, _) = Read(body, Paragraph(Field("SEQ Header", Text("Header 4"))));
        NoFieldRisk(diagnostics);
        var table = doc.BodyElements.OfType<DocxTableElement>().Single().Table;
        string cellText = string.Concat(table.Rows.Single().Cells.Single().Paragraphs.SelectMany(p => p.Runs).Select(r => r.Text));
        TestAssert.Equal("Cached date", cellText);
        TestAssert.Equal("Header 4", string.Concat(doc.HeaderParagraphs.SelectMany(p => p.Runs).Select(r => r.Text)));
    }

    private static void NoFieldRisk(List<OoxPdfDiagnostic> diagnostics) =>
        TestAssert.True(diagnostics.All(d => d.Id != "DOCX_UNSUPPORTED_COMPLEX_FIELD"), "Rendered cached result must not require field fallback.");

    private static (DocxDocument Document, List<OoxPdfDiagnostic> Diagnostics, string Path) Read(string body, string? header = null)
    {
        var parts = new Dictionary<string, string>
        {
            ["[Content_Types].xml"] = "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/>" +
                (header is null ? "" : "<Override PartName=\"/word/header1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.header+xml\"/>") + "</Types>",
            ["_rels/.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/></Relationships>",
            ["word/document.xml"] = "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><w:body>" + body + "<w:sectPr>" +
                (header is null ? "" : "<w:headerReference w:type=\"default\" r:id=\"header\"/>") + "</w:sectPr></w:body></w:document>"
        };
        if (header is not null)
        {
            parts["word/header1.xml"] = "<w:hdr xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\">" + header + "</w:hdr>";
            parts["word/_rels/document.xml.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"header\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/header\" Target=\"header1.xml\"/></Relationships>";
        }
        string path = TestFixtures.WriteTempPackage(".docx", parts);
        using var stream = File.OpenRead(path);
        var package = OoxPackage.Open(stream, default);
        var diagnostics = new List<OoxPdfDiagnostic>();
        var doc = new DocxReader().Read(package, diagnostics.Add, default, OoxPdfDocxMarkupMode.Final);
        return (doc, diagnostics, path);
    }
}
