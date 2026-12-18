using System.Net;
using System.Text;

namespace Vesper;

/// <summary>Small dependency-free HTML tree for anime release pages and search cards.</summary>
internal sealed class HtmlNode
{
    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta",
        "param", "source", "track", "wbr"
    };

    internal string Tag { get; }
    internal bool IsText { get; }
    internal string TextValue { get; }
    internal Dictionary<string, string> Attributes { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal List<HtmlNode> Children { get; } = new();
    internal HtmlNode? Parent { get; private set; }
    internal string RawInner { get; set; } = string.Empty;
    internal int ContentStart { get; set; }

    private HtmlNode(string tag, bool isText, string text)
    {
        Tag = tag;
        IsText = isText;
        TextValue = text;
    }

    internal static HtmlNode Element(string tag, Dictionary<string, string>? attributes = null)
    {
        HtmlNode node = new(tag, false, string.Empty);
        if (attributes != null)
            foreach (KeyValuePair<string, string> pair in attributes)
                node.Attributes[pair.Key] = pair.Value;
        return node;
    }

    internal static HtmlNode Text(string text)
    {
        return new HtmlNode("#text", true, text);
    }

    internal static bool IsVoid(string tag)
    {
        return VoidTags.Contains(tag);
    }

    internal void Add(HtmlNode child)
    {
        child.Parent = this;
        Children.Add(child);
    }

    internal bool HasAttribute(string name)
    {
        return Attributes.ContainsKey(name);
    }

    internal string Attr(string name)
    {
        return Attributes.TryGetValue(name, out string? value) ? value : string.Empty;
    }

    internal bool HasClass(string className)
    {
        if (!Attributes.TryGetValue("class", out string? classes) || string.IsNullOrWhiteSpace(classes))
            return false;
        foreach (string token in classes.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            if (string.Equals(token, className, StringComparison.Ordinal))
                return true;
        return false;
    }

    internal IEnumerable<HtmlNode> ElementChildren()
    {
        foreach (HtmlNode child in Children)
            if (!child.IsText) yield return child;
    }

    internal IEnumerable<HtmlNode> Descendants()
    {
        foreach (HtmlNode child in Children)
        {
            if (child.IsText) continue;
            yield return child;
            foreach (HtmlNode nested in child.Descendants())
                yield return nested;
        }
    }

    internal HtmlNode? FirstDescendant(string tag)
    {
        foreach (HtmlNode child in Children)
        {
            if (child.IsText) continue;
            if (string.Equals(child.Tag, tag, StringComparison.OrdinalIgnoreCase)) return child;
            HtmlNode? nested = child.FirstDescendant(tag);
            if (nested != null) return nested;
        }
        return null;
    }

    internal HtmlNode? NextElementSibling()
    {
        if (Parent == null) return null;
        int index = Parent.Children.IndexOf(this);
        for (int i = index + 1; index >= 0 && i < Parent.Children.Count; i++)
            if (!Parent.Children[i].IsText) return Parent.Children[i];
        return null;
    }

    internal string InnerHtml()
    {
        return RawInner;
    }

    internal string Text()
    {
        StringBuilder output = new();
        AppendText(this, output);
        return output.ToString();
    }

    private static void AppendText(HtmlNode node, StringBuilder output)
    {
        if (node.IsText)
        {
            output.Append(node.TextValue);
            return;
        }
        if (string.Equals(node.Tag, "script", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(node.Tag, "style", StringComparison.OrdinalIgnoreCase))
            return;
        foreach (HtmlNode child in node.Children)
        {
            AppendText(child, output);
            if (!child.IsText && child.Tag is "br" or "p" or "div") output.Append(' ');
        }
    }
}

internal sealed class HtmlDocument
{
    internal HtmlNode Root { get; }
    internal List<HtmlNode> Elements { get; } = new();

    private HtmlDocument(HtmlNode root)
    {
        Root = root;
    }

    internal static HtmlDocument Parse(string? html)
    {
        HtmlNode root = HtmlNode.Element("#document");
        HtmlDocument document = new(root);
        if (string.IsNullOrEmpty(html)) return document;

        List<HtmlNode> stack = new() { root };
        int i = 0;
        int length = html.Length;
        while (i < length)
        {
            if (html[i] != '<')
            {
                int next = html.IndexOf('<', i);
                if (next < 0) next = length;
                string raw = html.Substring(i, next - i);
                stack[^1].Add(HtmlNode.Text(WebUtility.HtmlDecode(raw)));
                i = next;
                continue;
            }
            if (i + 1 >= length)
            {
                stack[^1].Add(HtmlNode.Text("<"));
                i++;
                continue;
            }
            if (string.CompareOrdinal(html, i, "<!--", 0, 4) == 0)
            {
                int end = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = end < 0 ? length : end + 3;
                continue;
            }
            char nextChar = html[i + 1];
            if (nextChar == '!' || nextChar == '?')
            {
                int end = html.IndexOf('>', i + 2);
                i = end < 0 ? length : end + 1;
                continue;
            }
            if (nextChar == '/')
            {
                int end = html.IndexOf('>', i + 2);
                if (end < 0) break;
                string name = ReadTagName(html, i + 2, end);
                CloseNode(html, stack, name, i);
                i = end + 1;
                continue;
            }
            if (!IsTagStart(nextChar))
            {
                stack[^1].Add(HtmlNode.Text("<"));
                i++;
                continue;
            }

            int cursor = i + 1;
            string tag = ReadTagName(html, cursor, length);
            if (tag.Length == 0)
            {
                stack[^1].Add(HtmlNode.Text("<"));
                i++;
                continue;
            }
            cursor += tag.Length;
            Dictionary<string, string> attributes = new(StringComparer.OrdinalIgnoreCase);
            bool selfClosing = false;
            bool closedTag = false;
            while (cursor < length)
            {
                while (cursor < length && char.IsWhiteSpace(html[cursor])) cursor++;
                if (cursor >= length) break;
                char c = html[cursor];
                if (c == '>')
                {
                    cursor++;
                    closedTag = true;
                    break;
                }
                if (c == '/' && cursor + 1 < length && html[cursor + 1] == '>')
                {
                    cursor += 2;
                    selfClosing = true;
                    closedTag = true;
                    break;
                }
                int nameStart = cursor;
                while (cursor < length && !char.IsWhiteSpace(html[cursor]) &&
                       html[cursor] != '=' && html[cursor] != '>' &&
                       !(html[cursor] == '/' && cursor + 1 < length && html[cursor + 1] == '>'))
                    cursor++;
                if (cursor == nameStart)
                {
                    cursor++;
                    continue;
                }
                string attrName = html.Substring(nameStart, cursor - nameStart).ToLowerInvariant();
                while (cursor < length && char.IsWhiteSpace(html[cursor])) cursor++;
                string attrValue = string.Empty;
                if (cursor < length && html[cursor] == '=')
                {
                    cursor++;
                    while (cursor < length && char.IsWhiteSpace(html[cursor])) cursor++;
                    if (cursor < length && (html[cursor] == '\'' || html[cursor] == '"'))
                    {
                        char quote = html[cursor++];
                        int valueStart = cursor;
                        int close = html.IndexOf(quote, cursor);
                        if (close < 0)
                        {
                            attrValue = html.Substring(valueStart);
                            cursor = length;
                        }
                        else
                        {
                            attrValue = html.Substring(valueStart, close - valueStart);
                            cursor = close + 1;
                        }
                    }
                    else
                    {
                        int valueStart = cursor;
                        while (cursor < length && !char.IsWhiteSpace(html[cursor]) && html[cursor] != '>')
                            cursor++;
                        attrValue = html.Substring(valueStart, cursor - valueStart);
                    }
                }
                if (!attributes.ContainsKey(attrName))
                    attributes[attrName] = WebUtility.HtmlDecode(attrValue);
            }
            if (!closedTag) break;

            HtmlNode node = HtmlNode.Element(tag, attributes);
            stack[^1].Add(node);
            document.Elements.Add(node);
            i = cursor;
            if (selfClosing || HtmlNode.IsVoid(tag))
            {
                node.RawInner = string.Empty;
                continue;
            }
            if (tag is "script" or "style")
            {
                string closeMarker = "</" + tag;
                int close = html.IndexOf(closeMarker, i, StringComparison.OrdinalIgnoreCase);
                if (close < 0)
                {
                    node.RawInner = html.Substring(i);
                    i = length;
                }
                else
                {
                    node.RawInner = html.Substring(i, close - i);
                    int gt = html.IndexOf('>', close + closeMarker.Length);
                    i = gt < 0 ? length : gt + 1;
                }
                continue;
            }
            node.ContentStart = i;
            if (stack.Count >= 128) throw new InvalidDataException("Слишком глубокая вложенность HTML");
            stack.Add(node);
        }

        for (int s = stack.Count - 1; s >= 1; s--)
        {
            HtmlNode node = stack[s];
            if (node.ContentStart <= length)
                node.RawInner = html.Substring(Math.Min(node.ContentStart, length));
        }
        return document;
    }

    private static void CloseNode(string html, List<HtmlNode> stack, string name, int closeStart)
    {
        if (name.Length == 0) return;
        for (int s = stack.Count - 1; s >= 1; s--)
        {
            if (!string.Equals(stack[s].Tag, name, StringComparison.OrdinalIgnoreCase)) continue;
            for (int k = stack.Count - 1; k > s; k--)
            {
                HtmlNode orphan = stack[k];
                if (orphan.ContentStart <= closeStart)
                    orphan.RawInner = html.Substring(orphan.ContentStart, closeStart - orphan.ContentStart);
                stack.RemoveAt(k);
            }
            HtmlNode node = stack[s];
            if (node.ContentStart <= closeStart)
                node.RawInner = html.Substring(node.ContentStart, closeStart - node.ContentStart);
            stack.RemoveAt(s);
            return;
        }
    }

    private static string ReadTagName(string html, int start, int end)
    {
        int cursor = start;
        while (cursor < end && IsTagNameChar(html[cursor])) cursor++;
        return html.Substring(start, cursor - start).ToLowerInvariant();
    }

    private static bool IsTagStart(char c)
    {
        return c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z';
    }

    private static bool IsTagNameChar(char c)
    {
        return c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' ||
               c == '-' || c == '_' || c == ':';
    }

    internal IEnumerable<HtmlNode> ByTag(string tag)
    {
        foreach (HtmlNode element in Elements)
            if (string.Equals(element.Tag, tag, StringComparison.OrdinalIgnoreCase))
                yield return element;
    }

    internal IEnumerable<HtmlNode> ByClass(string tag, string className)
    {
        foreach (HtmlNode element in Elements)
            if (string.Equals(element.Tag, tag, StringComparison.OrdinalIgnoreCase) && element.HasClass(className))
                yield return element;
    }
}
