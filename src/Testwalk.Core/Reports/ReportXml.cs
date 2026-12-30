using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Testwalk.Reports;

/// <summary>
/// Reads a test report written by a tool as XML, after taking out what XML 1.0 forbids. A test
/// runner copies what a test printed into its report (a failure's message, a test's stdout), and a
/// coloured assertion diff puts terminal escapes there: 0x1B is not an XML 1.0 character, so the
/// whole report failed to parse and a red suite read as an unreadable one. The escape sequences go whole (<c>ESC[31m</c>, not just the ESC, which would
/// leave <c>[31m</c> in a test's name and message), whether written raw or as a character
/// reference; then every other character XML 1.0 forbids goes, raw or referenced.
/// <para>Cleaning the text is chosen over <c>XmlReaderSettings.CheckCharacters = false</c>: that
/// lets a forbidden character through into the parsed values, so the escape codes would reach every
/// failure message a turn reads, and what it lets through differs between raw characters and
/// references. Cleaning keeps the parse strict for everything else: a report that is not XML once
/// cleaned is still not XML.</para>
/// <para>Only reports a tool writes are read here. A project's own file worktrack edits and writes
/// back (<c>Directory.Packages.props</c>, which <c>testwalk init</c> reads) is never cleaned:
/// writing it back would drop characters from a person's file without saying so.</para>
/// </summary>
public static partial class ReportXml
{
    /// <summary>The report at <paramref name="path"/>, cleaned (<see cref="Clean"/>) and parsed; one that is still not XML throws <see cref="XmlException"/>.</summary>
    public static XDocument Load(string path) => XDocument.Parse(Clean(File.ReadAllText(path)));

    /// <summary>
    /// The name of the report's root, then each of its elements called <paramref name="name"/>, one at a time: a report of 50,000 tests is
    /// never held whole. One that is not XML throws <see cref="XmlException"/> at its fault, once what stands before it is given.
    /// </summary>
    public static (string Root, IEnumerable<XElement> Elements) Stream(string path, string name)
    {
        var reader = XmlReader.Create(new StringReader(Clean(File.ReadAllText(path))), new() { DtdProcessing = DtdProcessing.Parse, MaxCharactersFromEntities = 10_000_000 });
        reader.MoveToContent();
        return (reader.LocalName, Elements());

        IEnumerable<XElement> Elements()
        {
            using (reader)
                while (!reader.EOF)
                    // ReadFrom leaves the reader on what follows the element, which may be the next one.
                    if (reader.NodeType == XmlNodeType.Element && reader.LocalName == name) yield return (XElement)XNode.ReadFrom(reader);
                    else reader.Read();
        }
    }

    /// <summary><paramref name="text"/> without terminal escape sequences and without any character XML 1.0 forbids, raw or as a character reference.</summary>
    public static string Clean(string text)
    {
        text = Escapes().Replace(text, "");
        text = CharacterReferences().Replace(text, m => Allowed(m) ? m.Value : "");
        // A surrogate is no Char on its own, so text holding a pair takes the walk that keeps it.
        var good = 0;
        while (good < text.Length && IsXmlChar(text[good])) good++;
        if (good == text.Length) return text;
        var kept = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                kept.Append(c).Append(text[++i]);
                continue;
            }
            if (!char.IsSurrogate(c) && IsXmlChar(c)) kept.Append(c);
        }
        return kept.ToString();
    }

    // XML 1.0's Char, less the surrogate pairs Clean keeps whole: #x9 | #xA | #xD | [#x20-#xD7FF] | [#xE000-#xFFFD].
    private static bool IsXmlChar(int c) => c is 0x9 or 0xA or 0xD or (>= 0x20 and <= 0xD7FF) or (>= 0xE000 and <= 0xFFFD) or (>= 0x10000 and <= 0x10FFFF);

    private static bool Allowed(Match reference)
    {
        var (digits, style) = reference.Groups["hex"].Success
            ? (reference.Groups["hex"].Value, NumberStyles.AllowHexSpecifier)
            : (reference.Groups["dec"].Value, NumberStyles.None);
        return int.TryParse(digits, style, CultureInfo.InvariantCulture, out var code) && IsXmlChar(code);
    }

    // ESC, raw or as a character reference, then the rest of its sequence: a CSI (ESC [ params
    // intermediates final, the colours), an OSC (ESC ] text, ended by BEL or ESC \), or a two-character escape.
    [GeneratedRegex(@"(?:\x1B|&\#(?:[xX]0*1[bB]|0*27);)(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\|&\#(?:[xX]0*7|0*7);)?|[@-Z\\-_])?")]
    private static partial Regex Escapes();

    [GeneratedRegex(@"&\#(?:[xX](?<hex>[0-9a-fA-F]{1,8})|(?<dec>[0-9]{1,10}));")]
    private static partial Regex CharacterReferences();
}
