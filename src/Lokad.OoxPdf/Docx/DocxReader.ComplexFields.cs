using System.Text;
using System.Xml.Linq;
using static Lokad.OoxPdf.Ooxml.OoxNamespaces;

namespace Lokad.OoxPdf.Docx;

internal sealed partial class DocxReader
{
    private sealed class ComplexFieldsPrepared;
    private sealed class ComplexFieldPlan(XElement begin, ComplexFieldPlan? parent)
    {
        public XElement Begin { get; } = begin;
        public ComplexFieldPlan? Parent { get; } = parent;
        public StringBuilder Instruction { get; } = new();
        public List<XElement> Instructions { get; } = [];
        public bool InResult, HasSeparate, Closed, CrossParagraph, RequiresManualSplit;
        public bool UseCached => HasSeparate && (CrossParagraph || !CanComputeComplexField(Instruction.ToString()));
    }
    private sealed record ComplexInstructionPlan(ComplexFieldPlan Field);
    private sealed record ComplexContinuation(ComplexFieldPlan Field, string Prefix, bool InResult);
    private sealed record ComplexParagraphPlan(IReadOnlyList<ComplexContinuation> Fields);

    // Word field instructions are a stream, not a paragraph property. Walk each story
    // independently before layout so nested instruction results cannot leak onto the page.
    // The OOXML package bytes are untouched; only this reader's private XML tree changes.
    private static void PrepareComplexFields(XElement root, CancellationToken token)
    {
        if (root.Annotation<ComplexFieldsPrepared>() is not null) return;
        root.AddAnnotation(new ComplexFieldsPrepared());
        bool Story(XElement e) => e.Name.Namespace == WordprocessingNamespace &&
            e.Name.LocalName is "body" or "hdr" or "ftr" or "footnote" or "endnote" or "comment" or "txbxContent";
        XElement[] stories = root.DescendantsAndSelf().Where(Story).ToArray();
        if (stories.Length == 0) stories = [root];
        foreach (var story in stories)
        {
            token.ThrowIfCancellationRequested();
            var stack = new List<ComplexFieldPlan>();
            var fields = new List<ComplexFieldPlan>();
            var hidden = new List<(XElement Node, ComplexFieldPlan Owner)>();
            var paragraphs = story.DescendantsAndSelf(WordprocessingNamespace + "p")
                .Where(p => ReferenceEquals(p.Ancestors().FirstOrDefault(Story) ?? root, story)).ToArray();
            foreach (var paragraph in paragraphs)
            {
                token.ThrowIfCancellationRequested();
                if (stack.Count != 0)
                {
                    foreach (var field in stack) field.CrossParagraph = true;
                    paragraph.AddAnnotation(new ComplexParagraphPlan(stack.Select(f =>
                        new ComplexContinuation(f, f.Instruction.ToString(), f.InResult)).ToArray()));
                }
                var children = paragraph.Descendants().Where(e =>
                    (e.Parent?.Name == WordprocessingNamespace + "r" || e.Name == WordprocessingNamespace + "fldSimple" || e.Name == MathNamespace + "oMathPara" ||
                        e.Name == MathNamespace + "oMath" && e.Parent?.Name != MathNamespace + "oMathPara") &&
                    ReferenceEquals(e.Ancestors(WordprocessingNamespace + "p").FirstOrDefault(), paragraph)).ToArray();
                foreach (XElement child in children)
                {
                    token.ThrowIfCancellationRequested();
                    if (child.Name == WordprocessingNamespace + "rPr") continue;
                    if (child.Name == WordprocessingNamespace + "br" &&
                        (string?)child.Attribute(WordprocessingNamespace + "type") is "page" or "column")
                        foreach (var field in stack) field.RequiresManualSplit = true;
                    var hiddenOwner = stack.LastOrDefault(f => !f.InResult);
                    if (child.Name == WordprocessingNamespace + "fldChar")
                    {
                        string? kind = (string?)child.Attribute(WordprocessingNamespace + "fldCharType");
                        if (kind == "begin")
                        {
                            if (stack.Count >= 128) throw new InvalidDataException("DOCX field nesting is too deep.");
                            if (hiddenOwner is not null) hidden.Add((child, hiddenOwner));
                            var field = new ComplexFieldPlan(child, stack.LastOrDefault());
                            stack.Add(field); fields.Add(field);
                        }
                        else if (kind is "separate" or "end" && stack.Count != 0)
                        {
                            var field = stack[^1];
                            var ancestorCode = stack.Take(stack.Count - 1).LastOrDefault(f => !f.InResult);
                            if (ancestorCode is not null) hidden.Add((child, ancestorCode));
                            if (kind == "separate") field.InResult = field.HasSeparate = true;
                            else { field.Closed = true; stack.RemoveAt(stack.Count - 1); }
                        }
                    }
                    else if (child.Name == WordprocessingNamespace + "instrText")
                    {
                        if (stack.Count == 0) continue;
                        var field = stack[^1];
                        if (!field.InResult)
                        {
                            field.Instruction.Append(child.Value);
                            field.Instructions.Add(child);
                            var ancestorCode = stack.Take(stack.Count - 1).LastOrDefault(f => !f.InResult);
                            if (ancestorCode is not null) hidden.Add((child, ancestorCode));
                        }
                    }
                    else if (hiddenOwner is not null) hidden.Add((child, hiddenOwner));
                }
            }
            foreach (var (node, owner) in hidden)
            {
                // No result to render: retain the unsupported diagnostic instead of claiming success.
                if (owner.HasSeparate && owner.Closed) node.Remove();
            }
            foreach (var field in fields)
            {
                foreach (var instruction in field.Instructions)
                    instruction.AddAnnotation(new ComplexInstructionPlan(field));
                field.Begin.AddAnnotation(new ComplexInstructionPlan(field));
            }
        }
    }

    private static bool CanComputeComplexField(string instruction)
    {
        if (ResolveFieldKind(instruction) is not (DocxFieldKind.Page or DocxFieldKind.NumPages)) return false;
        string[] tokens = instruction.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        // Page counters remain dynamic when every switch keeps the default decimal display:
        // Arabic is that default, and MERGEFORMAT/CHARFORMAT only carry formatting. Word's
        // "Page X of Y" writes `PAGE \* Arabic \* MERGEFORMAT`. Other number/date picture
        // switches and nested/cross-paragraph fields use the authored cached display instead.
        for (int i = 1; i < tokens.Length; i++)
        {
            string format;
            if (tokens[i] == "\\*" && i + 1 < tokens.Length) format = tokens[++i];
            else if (tokens[i].StartsWith("\\*", StringComparison.Ordinal) && tokens[i].Length > 2) format = tokens[i][2..];
            else return false;
            if (!format.Equals("Arabic", StringComparison.OrdinalIgnoreCase) &&
                !format.Equals("MERGEFORMAT", StringComparison.OrdinalIgnoreCase) &&
                !format.Equals("CHARFORMAT", StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private static DocxHyperlinkSpan? ComplexHyperlink(string instruction, int sourceStart, int sourceCount,
        int textStart, int textCount, int textLength)
    {
        // Field arguments permit quoted URLs/bookmark names and escaped quotes. Do not execute
        // instructions or resolve external targets; the cached runs are the visible result.
        var tokens = new List<string>();
        var word = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < instruction.Length; i++)
        {
            char c = instruction[i];
            if (c == '\\' && i + 1 < instruction.Length && instruction[i + 1] == '"') { word.Append('"'); i++; }
            else if (c == '"') quoted = !quoted;
            else if (char.IsWhiteSpace(c) && !quoted)
            { if (word.Length > 0) { tokens.Add(word.ToString()); word.Clear(); } }
            else word.Append(c);
        }
        if (word.Length > 0) tokens.Add(word.ToString());
        if (quoted || tokens.Count == 0) return null;
        string? target = null, anchor = null, tooltip = null;
        if (tokens[0].Equals("HYPERLINK", StringComparison.OrdinalIgnoreCase))
        {
            for (int i = 1; i < tokens.Count; i++)
            {
                string t = tokens[i];
                if (t.Equals("\\l", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count) anchor = tokens[++i];
                else if (t.Equals("\\o", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count) tooltip = tokens[++i];
                else if (t.Equals("\\t", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count) i++;
                else if (!t.StartsWith('\\') && target is null) target = t;
            }
        }
        else if ((tokens[0].Equals("REF", StringComparison.OrdinalIgnoreCase) || tokens[0].Equals("PAGEREF", StringComparison.OrdinalIgnoreCase)) &&
            tokens.Count >= 3 && tokens.Any(t => t.Equals("\\h", StringComparison.OrdinalIgnoreCase))) anchor = tokens[1];
        else return null;
        if (target is null && anchor is null) return null;
        if (target is not null && anchor is not null) { target += "#" + anchor; anchor = null; }
        return new(null, anchor, tooltip, null, target, target is null ? null : "External", null,
            sourceStart, sourceCount, textStart, textCount, textLength);
    }
}
