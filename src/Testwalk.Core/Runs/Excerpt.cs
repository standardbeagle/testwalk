using System.Globalization;
using System.Text;

namespace Testwalk.Runs;

/// <summary>
/// A text longer than a reader is handed, cut to its first and last parts, with the cut said in words
/// at the top and where it is made, and where the whole is. The tail gets two thirds of the room,
/// since a failure is usually at the end of what printed it (the failing test, the last error); the
/// head keeps what the run was and how it started. Each part ends or starts at a line where one falls
/// in its outer quarter, so a line is cut only when it is longer than that. This is the one way a long
/// source is shortened for an agent: a prompt's source past its budget (<see cref="Prompts.PromptSources"/>)
/// and a child's output a finding cites (<see cref="ChildOutput"/>) both read this way, and both name
/// a file holding the whole.
/// </summary>
public static class Excerpt
{
    /// <summary>The bytes <paramref name="text"/> takes as UTF-8, the unit every budget here is in.</summary>
    public static int Bytes(string text) => Encoding.UTF8.GetByteCount(text);

    /// <summary>
    /// <paramref name="text"/> as it is when it fits in <paramref name="budget"/> bytes; otherwise its
    /// first and last parts, the notes included within the budget. <paramref name="whole"/> says where
    /// the whole is (a sentence naming the file), and is stated at the top and at the cut.
    /// </summary>
    public static string HeadAndTail(string text, int budget, string whole)
    {
        var total = Bytes(text);
        if (total <= budget) return text;
        var top = $"[Cut: this is {total.ToString("N0", CultureInfo.InvariantCulture)} bytes, past the {budget.ToString("N0", CultureInfo.InvariantCulture)} it may take here, "
            + $"so only its first and last parts follow. {whole}]\n\n";
        var room = budget - Bytes(top) - Bytes(Gap(total, whole));
        if (room < 64) throw new ArgumentOutOfRangeException(nameof(budget), budget, $"a budget of {budget} bytes leaves no room for an excerpt beside its notes");
        var head = Head(text, room / 3);
        var tail = Tail(text, room - Bytes(head));
        return top + head + Gap(total - Bytes(head) - Bytes(tail), whole) + tail;
    }

    private static string Gap(int cut, string whole) =>
        $"\n\n[... {cut.ToString("N0", CultureInfo.InvariantCulture)} bytes cut here. {whole}]\n\n";

    // The longest prefix within the bytes, ending after a newline when one falls in its last quarter.
    private static string Head(string text, int bytes)
    {
        var end = Fit(text, 0, bytes, forward: true);
        var line = text.LastIndexOf('\n', Math.Max(0, end - 1), end);
        if (line >= 0 && line + 1 >= end - end / 4) end = line + 1;
        return text[..end];
    }

    // The longest suffix within the bytes, starting after a newline when one falls in its first quarter.
    private static string Tail(string text, int bytes)
    {
        var start = Fit(text, text.Length, bytes, forward: false);
        var span = text.Length - start;
        var line = start < text.Length ? text.IndexOf('\n', start, Math.Min(span, span / 4 + 1)) : -1;
        if (line >= 0 && line + 1 < text.Length) start = line + 1;
        return text[start..];
    }

    // How far from `from` the text runs within the bytes, never splitting a surrogate pair: the end index going forward, the start index going back.
    private static int Fit(string text, int from, int bytes, bool forward)
    {
        var used = 0;
        var at = from;
        while (forward ? at < text.Length : at > 0)
        {
            var c = forward ? text[at] : text[at - 1];
            var pair = forward
                ? char.IsHighSurrogate(c) && at + 1 < text.Length && char.IsLowSurrogate(text[at + 1])
                : char.IsLowSurrogate(c) && at - 1 > 0 && char.IsHighSurrogate(text[at - 2]);
            var width = pair ? 4 : c < 0x80 ? 1 : c < 0x800 ? 2 : 3;
            if (used + width > bytes) break;
            used += width;
            at += (forward ? 1 : -1) * (pair ? 2 : 1);
        }
        return at;
    }
}
