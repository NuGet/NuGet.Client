// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace NuGet.CommandLine.XPlat
{
    /// <summary>
    /// A model of the text of an XML file that keeps the exact text of every node, so that edits of element values, attribute
    /// values and child elements only change the text of the edited nodes. Child elements are inserted with the whitespace that
    /// MSBuild's construction model uses when it preserves the formatting of a file.
    /// </summary>
    /// <remarks>
    /// The model supports the subset of XML that MSBuild files use: elements, attributes, text, comments, CDATA sections and
    /// processing instructions. Text, including entity references, is kept as it is written in the file.
    /// </remarks>
    internal sealed class XmlTextDocument
    {
        private const string DefaultIndentation = "  ";

        private readonly Dictionary<int, XmlTextElement> _elementsByOffset;
        private readonly List<int> _lineStarts;

        private XmlTextDocument(List<XmlTextNode> nodes, XmlTextElement root, Dictionary<int, XmlTextElement> elementsByOffset, List<int> lineStarts, string newLine)
        {
            Nodes = nodes;
            Root = root;
            _elementsByOffset = elementsByOffset;
            _lineStarts = lineStarts;
            NewLine = newLine;
        }

        /// <summary>
        /// The top-level nodes of the document.
        /// </summary>
        public List<XmlTextNode> Nodes { get; }

        /// <summary>
        /// The document element.
        /// </summary>
        public XmlTextElement Root { get; }

        /// <summary>
        /// The line break that the document uses, which is used for the line breaks of inserted elements.
        /// </summary>
        public string NewLine { get; }

        /// <summary>
        /// Parses the text of an XML document.
        /// </summary>
        /// <exception cref="FormatException">The text isn't a well-formed document of the supported subset of XML.</exception>
        public static XmlTextDocument Parse(string text)
        {
            var nodes = new List<XmlTextNode>();
            var elementsByOffset = new Dictionary<int, XmlTextElement>();
            var openElements = new Stack<XmlTextElement>();
            XmlTextElement? root = null;
            List<XmlTextNode> current = nodes;
            int position = 0;

            while (position < text.Length)
            {
                if (text[position] != '<')
                {
                    int end = text.IndexOf('<', position);
                    if (end < 0)
                    {
                        end = text.Length;
                    }

                    string run = text.Substring(position, end - position);
                    current.Add(new XmlTextRun(IsWhitespace(run) ? XmlTextRunKind.Whitespace : XmlTextRunKind.Text, run));
                    position = end;
                }
                else if (string.CompareOrdinal(text, position, "<!--", 0, 4) == 0)
                {
                    position = AddRun(text, position, "-->", XmlTextRunKind.Comment, current);
                }
                else if (string.CompareOrdinal(text, position, "<![CDATA[", 0, 9) == 0)
                {
                    position = AddRun(text, position, "]]>", XmlTextRunKind.Other, current);
                }
                else if (string.CompareOrdinal(text, position, "<?", 0, 2) == 0)
                {
                    position = AddRun(text, position, "?>", XmlTextRunKind.Other, current);
                }
                else if (string.CompareOrdinal(text, position, "<!", 0, 2) == 0)
                {
                    throw new FormatException("Document type declarations aren't supported.");
                }
                else if (string.CompareOrdinal(text, position, "</", 0, 2) == 0)
                {
                    int end = text.IndexOf('>', position);
                    if (end < 0 || openElements.Count == 0)
                    {
                        throw new FormatException("Unexpected end tag.");
                    }

                    XmlTextElement element = openElements.Pop();
                    if (!string.Equals(text.Substring(position + 2, end - position - 2).TrimEnd(), element.Name, StringComparison.Ordinal))
                    {
                        throw new FormatException("Mismatched end tag.");
                    }

                    element.EndTag = text.Substring(position, end + 1 - position);
                    current = openElements.Count > 0 ? openElements.Peek().Children : nodes;
                    position = end + 1;
                }
                else
                {
                    XmlTextElement element = ParseStartTag(text, ref position, current);
                    if (openElements.Count == 0)
                    {
                        if (root is not null)
                        {
                            throw new FormatException("Multiple document elements.");
                        }

                        root = element;
                    }

                    current.Add(element);
                    elementsByOffset.Add(element.Offset, element);
                    if (!element.IsOriginallyEmpty)
                    {
                        openElements.Push(element);
                        current = element.Children;
                    }
                }
            }

            if (openElements.Count > 0 || root is null)
            {
                throw new FormatException("Incomplete document.");
            }

            return new XmlTextDocument(nodes, root, elementsByOffset, GetLineStarts(text), GetNewLine(text));
        }

        /// <summary>
        /// Gets the element whose start tag begins at the given position, which MSBuild reports as the location of an element.
        /// </summary>
        /// <param name="line">The 1-based line number.</param>
        /// <param name="column">The 1-based column of the <c>&lt;</c> character that begins the start tag.</param>
        public XmlTextElement? FindElement(int line, int column)
        {
            if (line < 1 || line > _lineStarts.Count || column < 1)
            {
                return null;
            }

            return _elementsByOffset.TryGetValue(_lineStarts[line - 1] + column - 1, out XmlTextElement? element) ? element : null;
        }

        /// <summary>
        /// Gets the text of the document, including its edits.
        /// </summary>
        public override string ToString()
        {
            var builder = new StringBuilder();
            foreach (XmlTextNode node in Nodes)
            {
                node.WriteTo(builder);
            }

            return builder.ToString();
        }

        internal static bool IsWhitespace(string text)
        {
            foreach (char c in text)
            {
                if (!IsWhitespace(c))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsWhitespace(char c) => c == ' ' || c == '\t' || c == '\r' || c == '\n';

        private static int AddRun(string text, int position, string terminator, XmlTextRunKind kind, List<XmlTextNode> nodes)
        {
            int end = text.IndexOf(terminator, position, StringComparison.Ordinal);
            if (end < 0)
            {
                throw new FormatException($"Missing '{terminator}'.");
            }

            end += terminator.Length;
            nodes.Add(new XmlTextRun(kind, text.Substring(position, end - position)));
            return end;
        }

        private static XmlTextElement ParseStartTag(string text, ref int position, List<XmlTextNode> owner)
        {
            int start = position;
            int p = position + 1;
            string name = ReadName(text, ref p);
            var attributes = new List<XmlTextAttribute>();
            bool isEmpty;

            while (true)
            {
                SkipWhitespace(text, ref p);
                if (p >= text.Length)
                {
                    throw new FormatException("Incomplete start tag.");
                }

                if (text[p] == '>')
                {
                    p++;
                    isEmpty = false;
                    break;
                }

                if (text[p] == '/')
                {
                    if (p + 1 >= text.Length || text[p + 1] != '>')
                    {
                        throw new FormatException("Invalid start tag.");
                    }

                    p += 2;
                    isEmpty = true;
                    break;
                }

                string attributeName = ReadName(text, ref p);
                SkipWhitespace(text, ref p);
                if (p >= text.Length || text[p] != '=')
                {
                    throw new FormatException("Missing attribute value.");
                }

                p++;
                SkipWhitespace(text, ref p);
                if (p >= text.Length || (text[p] != '"' && text[p] != '\''))
                {
                    throw new FormatException("Missing attribute value.");
                }

                char quote = text[p];
                int valueStart = p + 1;
                int valueEnd = text.IndexOf(quote, valueStart);
                if (valueEnd < 0)
                {
                    throw new FormatException("Incomplete attribute value.");
                }

                attributes.Add(new XmlTextAttribute(attributeName, text.Substring(valueStart, valueEnd - valueStart), quote, valueStart - start, valueEnd - start));
                p = valueEnd + 1;
            }

            position = p;
            return new XmlTextElement(name, text.Substring(start, p - start), attributes, isEmpty, owner, start);
        }

        private static string ReadName(string text, ref int position)
        {
            int start = position;
            while (position < text.Length && !IsWhitespace(text[position]) && text[position] != '/' && text[position] != '>' && text[position] != '=')
            {
                position++;
            }

            if (position == start)
            {
                throw new FormatException("Missing name.");
            }

            return text.Substring(start, position - start);
        }

        private static void SkipWhitespace(string text, ref int position)
        {
            while (position < text.Length && IsWhitespace(text[position]))
            {
                position++;
            }
        }

        /// <summary>
        /// Gets the offsets at which lines begin. As in XML parsers, <c>\r\n</c>, <c>\r</c> and <c>\n</c> each end a line.
        /// </summary>
        private static List<int> GetLineStarts(string text)
        {
            var lineStarts = new List<int> { 0 };
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\r')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        i++;
                    }

                    lineStarts.Add(i + 1);
                }
                else if (text[i] == '\n')
                {
                    lineStarts.Add(i + 1);
                }
            }

            return lineStarts;
        }

        private static string GetNewLine(string text)
        {
            int index = text.IndexOfAny(['\r', '\n']);
            if (index < 0)
            {
                return Environment.NewLine;
            }

            if (text[index] == '\n')
            {
                return "\n";
            }

            return index + 1 < text.Length && text[index + 1] == '\n' ? "\r\n" : "\r";
        }

        internal static string EscapeText(string value)
            => value.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);

        internal static string EscapeAttribute(string value, char quote)
            => EscapeText(value).Replace(quote == '"' ? "\"" : "'", quote == '"' ? "&quot;" : "&apos;", StringComparison.Ordinal);

        internal static string GetDefaultIndentation() => DefaultIndentation;
    }

    internal abstract class XmlTextNode
    {
        public abstract void WriteTo(StringBuilder builder);
    }

    internal enum XmlTextRunKind
    {
        Text,
        Whitespace,
        Comment,
        Other,
    }

    /// <summary>
    /// A node other than an element: text, whitespace, a comment, a CDATA section, or a processing instruction.
    /// </summary>
    internal sealed class XmlTextRun : XmlTextNode
    {
        public XmlTextRun(XmlTextRunKind kind, string text)
        {
            Kind = kind;
            Text = text;
        }

        public XmlTextRunKind Kind { get; }

        public string Text { get; }

        public bool IsWhitespace => Kind == XmlTextRunKind.Whitespace;

        public override void WriteTo(StringBuilder builder) => builder.Append(Text);
    }

    /// <summary>
    /// An attribute of an element, with its value as it is written in the file.
    /// </summary>
    internal sealed class XmlTextAttribute
    {
        public XmlTextAttribute(string name, string rawValue, char quote, int valueStart, int valueEnd)
        {
            Name = name;
            RawValue = rawValue;
            Quote = quote;
            ValueStart = valueStart;
            ValueEnd = valueEnd;
        }

        public string Name { get; }

        /// <summary>
        /// The value as it is written in the file, or as it is written after an edit.
        /// </summary>
        public string RawValue { get; set; }

        public char Quote { get; }

        /// <summary>
        /// The offset of the value in the original start tag, or -1 for an added attribute.
        /// </summary>
        public int ValueStart { get; }

        public int ValueEnd { get; }

        public bool IsEdited { get; set; }
    }

    internal sealed class XmlTextElement : XmlTextNode
    {
        private readonly string? _startTag;
        private readonly List<XmlTextAttribute> _attributes;

        public XmlTextElement(string name, string? startTag, List<XmlTextAttribute> attributes, bool isEmpty, List<XmlTextNode> owner, int offset)
        {
            Name = name;
            _startTag = startTag;
            _attributes = attributes;
            IsOriginallyEmpty = isEmpty;
            Owner = owner;
            Offset = offset;
        }

        /// <summary>
        /// Creates an element that isn't in the document yet.
        /// </summary>
        public static XmlTextElement CreateNew(string name) => new(name, startTag: null, new List<XmlTextAttribute>(), isEmpty: true, owner: new List<XmlTextNode>(), offset: -1);

        public string Name { get; }

        /// <summary>
        /// Whether the element was added to the document.
        /// </summary>
        public bool IsNew => _startTag is null;

        /// <summary>
        /// Whether the start tag of the element ends with <c>/&gt;</c>, or the element is new.
        /// </summary>
        public bool IsOriginallyEmpty { get; }

        /// <summary>
        /// The offset of the element in the original text, or -1 for a new element.
        /// </summary>
        public int Offset { get; }

        /// <summary>
        /// The list of nodes that contains the element.
        /// </summary>
        public List<XmlTextNode> Owner { get; private set; }

        public List<XmlTextNode> Children { get; } = new();

        public string? EndTag { get; set; }

        public IEnumerable<XmlTextElement> ChildElements => Children.OfType<XmlTextElement>();

        /// <summary>
        /// Gets the value of an attribute as it is written in the file, or <see langword="null"/> if the element doesn't have the attribute.
        /// </summary>
        public string? GetRawAttributeValue(string name) => FindAttribute(name)?.RawValue;

        /// <summary>
        /// Sets the value of an attribute. Attributes can only be added to new elements.
        /// </summary>
        public void SetAttributeValue(string name, string value)
        {
            XmlTextAttribute? attribute = FindAttribute(name);
            if (attribute is not null)
            {
                attribute.RawValue = XmlTextDocument.EscapeAttribute(value, attribute.Quote);
                attribute.IsEdited = true;
            }
            else if (IsNew)
            {
                _attributes.Add(new XmlTextAttribute(name, XmlTextDocument.EscapeAttribute(value, '"'), '"', -1, -1));
            }
            else
            {
                throw new InvalidOperationException("Attributes can only be added to new elements.");
            }
        }

        /// <summary>
        /// Gets the content of the element as it is written in the file, when it is empty or a single text node.
        /// </summary>
        public string? GetRawTextValue()
        {
            return Children.Count switch
            {
                0 => string.Empty,
                1 when Children[0] is XmlTextRun { Kind: XmlTextRunKind.Text or XmlTextRunKind.Whitespace } run => run.Text,
                _ => null,
            };
        }

        /// <summary>
        /// Replaces the content of the element with text.
        /// </summary>
        public void SetTextValue(string value)
        {
            Children.Clear();
            if (value.Length > 0)
            {
                Children.Add(new XmlTextRun(XmlTextRunKind.Text, XmlTextDocument.EscapeText(value)));
            }
        }

        /// <summary>
        /// Inserts a new child element, matching the formatting of the surrounding elements the way MSBuild's construction model
        /// does when it preserves the formatting of a file.
        /// </summary>
        /// <param name="child">The new element.</param>
        /// <param name="previousSibling">The child element that the new element follows, or <see langword="null"/> to insert it before the other child elements.</param>
        /// <param name="newLine">The line break to use when the new element is the only child element.</param>
        public void InsertChild(XmlTextElement child, XmlTextElement? previousSibling, string newLine)
        {
            child.Owner = Children;

            if (previousSibling is not null)
            {
                // Insert after the previous sibling, and after the comments and the whitespace without line breaks that follow it,
                // preceded by a copy of the whitespace that precedes the previous sibling.
                int index = Children.IndexOf(previousSibling);
                int insertAfter = index;
                while (insertAfter + 1 < Children.Count
                    && Children[insertAfter + 1] is XmlTextRun next
                    && (next.Kind == XmlTextRunKind.Comment || (next.IsWhitespace && next.Text.IndexOfAny(['\r', '\n']) < 0)))
                {
                    insertAfter++;
                }

                Children.Insert(insertAfter + 1, child);
                if (index > 0 && Children[index - 1] is XmlTextRun { IsWhitespace: true } whitespace)
                {
                    Children.Insert(insertAfter + 1, new XmlTextRun(XmlTextRunKind.Whitespace, whitespace.Text));
                }

                return;
            }

            int nextSiblingIndex = Children.FindIndex(node => node is XmlTextElement);
            if (nextSiblingIndex >= 0)
            {
                // Insert before the first child element, followed by a copy of the whitespace that precedes the new element.
                Children.Insert(nextSiblingIndex, child);
                if (nextSiblingIndex > 0 && Children[nextSiblingIndex - 1] is XmlTextRun { IsWhitespace: true } whitespace)
                {
                    Children.Insert(nextSiblingIndex + 1, new XmlTextRun(XmlTextRunKind.Whitespace, whitespace.Text));
                }

                return;
            }

            // The new element is the only child element. Leading whitespace is replaced with a line break and the indentation
            // of this element plus the default indentation, and the new element is followed by a line break and the indentation
            // of this element.
            Children.Add(child);
            if (Children[0] is XmlTextRun { IsWhitespace: true })
            {
                Children.RemoveAt(0);
            }

            string indentation = GetIndentation();
            int childIndex = Children.IndexOf(child);
            Children.Insert(childIndex + 1, new XmlTextRun(XmlTextRunKind.Whitespace, newLine + indentation));
            Children.Insert(childIndex, new XmlTextRun(XmlTextRunKind.Whitespace, newLine + indentation + XmlTextDocument.GetDefaultIndentation()));
        }

        /// <summary>
        /// Gets the text that follows the last line break of the whitespace that precedes this element.
        /// </summary>
        private string GetIndentation()
        {
            int index = Owner.IndexOf(this);
            if (index <= 0 || Owner[index - 1] is not XmlTextRun { IsWhitespace: true } whitespace)
            {
                return string.Empty;
            }

            int lastNewLine = whitespace.Text.LastIndexOf('\n');
            return lastNewLine < 0 ? string.Empty : whitespace.Text.Substring(lastNewLine + 1);
        }

        public override void WriteTo(StringBuilder builder)
        {
            bool hasChildren = Children.Count > 0;

            if (_startTag is null)
            {
                builder.Append('<').Append(Name);
                foreach (XmlTextAttribute attribute in _attributes)
                {
                    builder.Append(' ').Append(attribute.Name).Append("=\"").Append(attribute.RawValue).Append('"');
                }

                builder.Append(hasChildren ? ">" : " />");
            }
            else
            {
                string startTag = GetEditedStartTag(_startTag);
                if (IsOriginallyEmpty && hasChildren)
                {
                    // The element gets content, so "/>" is replaced with ">".
                    startTag = startTag.Substring(0, startTag.Length - 2).TrimEnd() + ">";
                }

                builder.Append(startTag);
            }

            if (IsOriginallyEmpty && !hasChildren)
            {
                return;
            }

            foreach (XmlTextNode child in Children)
            {
                child.WriteTo(builder);
            }

            builder.Append(EndTag ?? "</" + Name + ">");
        }

        private string GetEditedStartTag(string startTag)
        {
            if (!_attributes.Any(attribute => attribute.IsEdited))
            {
                return startTag;
            }

            var builder = new StringBuilder(startTag.Length);
            int position = 0;
            foreach (XmlTextAttribute attribute in _attributes)
            {
                if (attribute.IsEdited)
                {
                    builder.Append(startTag, position, attribute.ValueStart - position).Append(attribute.RawValue);
                    position = attribute.ValueEnd;
                }
            }

            builder.Append(startTag, position, startTag.Length - position);
            return builder.ToString();
        }

        private XmlTextAttribute? FindAttribute(string name)
            => _attributes.Find(attribute => string.Equals(attribute.Name, name, StringComparison.Ordinal));
    }
}
