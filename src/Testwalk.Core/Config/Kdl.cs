using System.Globalization;
using System.Text;

namespace Testwalk.Config;

/// <summary>
/// One node of a KDL document: a name, its positional arguments (string, integer or boolean)
/// and its child nodes. <see cref="Line"/> is where its name starts, for messages.
/// </summary>
public sealed record KdlNode(string Name, IReadOnlyList<object> Args, IReadOnlyList<KdlNode> Children, int Line);

/// <summary>The document is not KDL this reader accepts; <see cref="Line"/> and <see cref="Column"/> are 1-based.</summary>
public sealed class KdlSyntaxException(int line, int column, string message)
    : FormatException($"line {line}, column {column}: {message}")
{
    public int Line { get; } = line;
    public int Column { get; } = column;
}

/// <summary>
/// Reads the part of KDL v2 that worktrack's configuration files use: nodes with bare names,
/// quoted-string, integer and <c>#true</c>/<c>#false</c> arguments, child blocks, <c>;</c> and
/// newline terminators, and <c>//</c> and <c>/* */</c> comments. Anything else (properties,
/// type annotations, raw strings, slashdash, line continuations) is refused where it starts, so a
/// file never means something other than what it says.
/// </summary>
public static class Kdl
{
    public static IReadOnlyList<KdlNode> Parse(string text) => new Reader(text).Nodes(topLevel: true);

    private sealed class Reader(string text)
    {
        private int _pos;
        private int _line = 1;
        private int _lineStart;

        public List<KdlNode> Nodes(bool topLevel)
        {
            var nodes = new List<KdlNode>();
            while (true)
            {
                SkipBlank(newlines: true);
                if (_pos == text.Length)
                {
                    if (!topLevel) throw Error("the document ends inside a '{' block");
                    return nodes;
                }
                if (text[_pos] == ';')
                {
                    _pos++;
                    continue;
                }
                if (text[_pos] == '}')
                {
                    if (topLevel) throw Error("'}' closes no block");
                    _pos++;
                    return nodes;
                }
                nodes.Add(Node());
            }
        }

        private KdlNode Node()
        {
            var line = _line;
            var name = BareName();
            var args = new List<object>();
            var children = (IReadOnlyList<KdlNode>)[];
            while (true)
            {
                SkipBlank(newlines: false);
                if (_pos == text.Length) break;
                var c = text[_pos];
                if (c is '\n' or ';') break;
                if (c == '}') break;
                if (c == '{')
                {
                    _pos++;
                    children = Nodes(topLevel: false);
                    SkipBlank(newlines: false);
                    if (_pos < text.Length && text[_pos] is not ('\n' or ';' or '}'))
                        throw Error("a node ends after its '{ }' block");
                    break;
                }
                if (c == '"') args.Add(QuotedString());
                else if (c == '#') args.Add(Keyword());
                else if (char.IsAsciiDigit(c) || (c is '-' or '+' && _pos + 1 < text.Length && char.IsAsciiDigit(text[_pos + 1])))
                    args.Add(Integer());
                else
                {
                    var (atLine, atColumn) = (_line, Column);
                    var word = BareName();
                    throw new KdlSyntaxException(atLine, atColumn, _pos < text.Length && text[_pos] == '='
                        ? $"properties ('{word}=') are not used in worktrack configuration; write a child node"
                        : $"'{word}' is not a value; quote a string");
                }
            }
            return new KdlNode(name, args, children, line);
        }

        private string BareName()
        {
            var start = _pos;
            while (_pos < text.Length && IsNameChar(text[_pos])) _pos++;
            if (_pos == start)
                throw Error(_pos < text.Length ? $"'{text[_pos]}' cannot start a node name" : "a node name is expected");
            if (char.IsAsciiDigit(text[start])) throw Error("a node name cannot start with a digit");
            return text[start.._pos];
        }

        private static bool IsNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.';

        private string QuotedString()
        {
            var startLine = _line;
            var startColumn = Column;
            _pos++;
            var value = new StringBuilder();
            while (true)
            {
                if (_pos == text.Length) throw new KdlSyntaxException(startLine, startColumn, "the string is never closed");
                var c = text[_pos++];
                if (c == '"') return value.ToString();
                if (c == '\n') throw Error("a quoted string does not span lines");
                if (c != '\\')
                {
                    value.Append(c);
                    continue;
                }
                if (_pos == text.Length) throw new KdlSyntaxException(startLine, startColumn, "the string is never closed");
                value.Append(text[_pos++] switch
                {
                    '"' => '"',
                    '\\' => '\\',
                    'n' => '\n',
                    't' => '\t',
                    'r' => '\r',
                    var other => throw Error($"'\\{other}' is not an escape this reader accepts (\\\" \\\\ \\n \\t \\r)"),
                });
            }
        }

        private bool Keyword()
        {
            var (line, column) = (_line, Column);
            var start = _pos;
            _pos++;
            while (_pos < text.Length && char.IsAsciiLetter(text[_pos])) _pos++;
            return text[start.._pos] switch
            {
                "#true" => true,
                "#false" => false,
                var other => throw new KdlSyntaxException(line, column, $"'{other}' is not #true or #false"),
            };
        }

        private long Integer()
        {
            var start = _pos;
            if (text[_pos] is '-' or '+') _pos++;
            while (_pos < text.Length && (char.IsAsciiDigit(text[_pos]) || text[_pos] == '_')) _pos++;
            if (_pos < text.Length && (IsNameChar(text[_pos]) || text[_pos] == '.'))
                throw Error("only whole decimal numbers are accepted");
            var digits = text[start.._pos].Replace("_", "");
            return long.TryParse(digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
                ? value
                : throw Error($"'{text[start.._pos]}' does not fit a 64-bit integer");
        }

        // Spaces, tabs and comments; newlines too when between nodes.
        private void SkipBlank(bool newlines)
        {
            while (_pos < text.Length)
            {
                var c = text[_pos];
                if (c is ' ' or '\t' or '\r' or '﻿') _pos++;
                else if (c == '\n' && newlines) NewLine();
                else if (c == '\\') throw Error("line continuations are not used in worktrack configuration");
                else if (c == '/' && Peek(1) == '/')
                {
                    while (_pos < text.Length && text[_pos] != '\n') _pos++;
                }
                else if (c == '/' && Peek(1) == '*') BlockComment();
                else if (c == '/' && Peek(1) == '-') throw Error("slashdash comments are not used in worktrack configuration");
                else return;
            }
        }

        private void BlockComment()
        {
            var (line, column) = (_line, Column);
            _pos += 2;
            while (_pos < text.Length && !(text[_pos] == '*' && Peek(1) == '/'))
            {
                if (text[_pos] == '\n') NewLine();
                else _pos++;
            }
            if (_pos == text.Length) throw new KdlSyntaxException(line, column, "the comment is never closed");
            _pos += 2;
        }

        private void NewLine()
        {
            _pos++;
            _line++;
            _lineStart = _pos;
        }

        private char Peek(int ahead) => _pos + ahead < text.Length ? text[_pos + ahead] : '\0';

        private int Column => _pos - _lineStart + 1;

        private KdlSyntaxException Error(string message) => new(_line, Column, message);
    }
}
