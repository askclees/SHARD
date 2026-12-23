using System.Text;

namespace SHARD.Controls;

/// <summary>Which column of the hex view a selection was made in.</summary>
public enum HexColumn { Hex, Text }

/// <summary>
/// Column layout, hit testing and formatting for <see cref="HexView"/>, kept free of Avalonia
/// types so they can be unit tested. Positions are in character columns (x) and rows (y), so
/// callers divide pixel positions by the character width and line height first.
/// </summary>
public static class HexLayout
{
    public const int BytesPerRow = 16;

    // Column layout (monospace characters):
    //
    //   "XXXX  "                          →  6 chars  (offset + 2 spaces)
    //   "XX " × 8 + " " + "XX " × 8      → 49 chars  (hex bytes, gap between groups)
    //   " |"                              →  2 chars  (separator)
    //   16 ASCII chars                    → 16 chars
    //   "|"                               →  1 char   (closing pipe)
    //   ─────────────────────────────────   74 chars total
    public const int ColHex    = 6;
    public const int ColSep    = 6 + 49;
    public const int ColAscii  = 6 + 49 + 2;
    public const int TotalCols = 6 + 49 + 2 + 16 + 1;  // 74

    public static int RowCount(int length) => (length + BytesPerRow - 1) / BytesPerRow;

    /// <summary>
    /// The byte directly under a position, and the column it is in, or -1 when the position is
    /// outside the hex and text columns or the data. A position past the end of a short last
    /// row's bytes, but still inside a column, gives that row's last byte.
    /// </summary>
    public static int HitTest(double charX, double row, int length, out HexColumn column)
    {
        column = HexColumn.Hex;
        if (length <= 0 || row < 0) return -1;
        int r = (int)row;
        if (r >= RowCount(length)) return -1;

        if (charX >= ColHex && charX < ColSep)
            return HexByteInRow(charX, r, length);
        if (charX >= ColAscii && charX < ColAscii + BytesPerRow)
        {
            column = HexColumn.Text;
            return TextByteInRow(charX, r, length);
        }
        return -1;
    }

    /// <summary>
    /// The nearest byte to a position while dragging a selection made in <paramref name="column"/>,
    /// so the selection keeps following the mouse outside the column and the data: left of the
    /// column gives the start of that row, right of it the end, above the data the first byte and
    /// below it the last. Returns -1 only when there is no data.
    /// </summary>
    public static int NearestByte(double charX, double row, int length, HexColumn column)
    {
        if (length <= 0) return -1;
        if (row < 0) return 0;
        int r = (int)row;
        if (r >= RowCount(length)) return length - 1;

        int rowStart = r * BytesPerRow;
        int rowLen   = Math.Min(BytesPerRow, length - rowStart);

        (int first, int end) = column == HexColumn.Hex
            ? (ColHex, ColSep)
            : (ColAscii, ColAscii + BytesPerRow);

        if (charX < first) return rowStart;
        if (charX >= end)  return rowStart + rowLen - 1;
        return column == HexColumn.Hex ? HexByteInRow(charX, r, length) : TextByteInRow(charX, r, length);
    }

    private static int HexByteInRow(double charX, int row, int length)
    {
        int rowStart = row * BytesPerRow;
        int rowLen   = Math.Min(BytesPerRow, length - rowStart);
        double rel = charX - ColHex;
        if (rel > 24) rel -= 1;  // skip the extra gap between the two groups of 8
        return rowStart + Math.Clamp((int)(rel / 3), 0, rowLen - 1);
    }

    private static int TextByteInRow(double charX, int row, int length)
    {
        int rowStart = row * BytesPerRow;
        int rowLen   = Math.Min(BytesPerRow, length - rowStart);
        return rowStart + Math.Clamp((int)(charX - ColAscii), 0, rowLen - 1);
    }

    /// <summary>The character the text column shows for a byte: printable ASCII as itself, anything else as '.'.</summary>
    public static char Printable(byte b) => b is >= 32 and < 127 ? (char)b : '.';

    /// <summary>Bytes as space-separated hex pairs, e.g. "53 51 4C".</summary>
    public static string FormatHex(ReadOnlySpan<byte> bytes)
    {
        var sb = new StringBuilder(bytes.Length * 3);
        for (int i = 0; i < bytes.Length; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(bytes[i].ToString("X2"));
        }
        return sb.ToString();
    }

    /// <summary>Bytes as the text column shows them, as one line with no breaks between rows.</summary>
    public static string FormatText(ReadOnlySpan<byte> bytes)
    {
        var chars = new char[bytes.Length];
        for (int i = 0; i < bytes.Length; i++) chars[i] = Printable(bytes[i]);
        return new string(chars);
    }
}
