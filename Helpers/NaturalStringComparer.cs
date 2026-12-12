using System;
using System.Collections.Generic;
using FastExplorer.Core;

namespace FastExplorer.Helpers
{
    public sealed class NaturalStringComparer : IComparer<string>
    {
        public static readonly NaturalStringComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x == null) return -1;
            if (y == null) return 1;
            if (string.Equals(x, y, StringComparison.Ordinal)) return 0;

            ReadOnlySpan<char> sx = x.AsSpan();
            ReadOnlySpan<char> sy = y.AsSpan();

            int ix = 0;
            int iy = 0;
            int leadingZeroTieBreak = 0;

            while (ix < sx.Length && iy < sy.Length)
            {
                char cx = sx[ix];
                char cy = sy[iy];

                if (IsAsciiDigit(cx) && IsAsciiDigit(cy))
                {
                    int endX = ix + 1;
                    while (endX < sx.Length && IsAsciiDigit(sx[endX])) endX++;

                    int endY = iy + 1;
                    while (endY < sy.Length && IsAsciiDigit(sy[endY])) endY++;

                    int sigStartX = ix;
                    while (sigStartX < endX && sx[sigStartX] == '0') sigStartX++;

                    int sigStartY = iy;
                    while (sigStartY < endY && sy[sigStartY] == '0') sigStartY++;

                    int sigLenX = endX - sigStartX;
                    int sigLenY = endY - sigStartY;

                    if (sigLenX != sigLenY)
                    {
                        return sigLenX < sigLenY ? -1 : 1;
                    }

                    for (int k = 0; k < sigLenX; k++)
                    {
                        char dx = sx[sigStartX + k];
                        char dy = sy[sigStartY + k];
                        if (dx != dy)
                        {
                            return dx < dy ? -1 : 1;
                        }
                    }

                    if (leadingZeroTieBreak == 0)
                    {
                        int rawLenX = endX - ix;
                        int rawLenY = endY - iy;
                        if (rawLenX != rawLenY)
                        {
                            // StrCmpLogicalW orders more leading zeros before fewer (e.g. "01" < "1")
                            leadingZeroTieBreak = rawLenX > rawLenY ? -1 : 1;
                        }
                    }

                    ix = endX;
                    iy = endY;
                    continue;
                }

                if (cx >= 128 || cy >= 128)
                {
                    return Win32Interop.StrCmpLogicalW(x, y);
                }

                if (cx == cy)
                {
                    ix++;
                    iy++;
                    continue;
                }

                bool xLetter = IsAsciiLetter(cx);
                bool yLetter = IsAsciiLetter(cy);
                if (xLetter && yLetter)
                {
                    int ux = cx & ~0x20;
                    int uy = cy & ~0x20;
                    if (ux != uy)
                    {
                        return ux - uy;
                    }
                    ix++;
                    iy++;
                    continue;
                }

                if (IsAsciiDigit(cx) && yLetter) return -1;
                if (xLetter && IsAsciiDigit(cy)) return 1;

                // Punctuation/whitespace/symbol collation matches OS StrCmpLogicalW
                return Win32Interop.StrCmpLogicalW(x, y);
            }

            if (ix < sx.Length || iy < sy.Length)
            {
                return ix < sx.Length ? 1 : -1;
            }

            return leadingZeroTieBreak;
        }

        private static bool IsAsciiDigit(char c) => (uint)(c - '0') <= ('9' - '0');
        private static bool IsAsciiLetter(char c) => (uint)((c | 0x20) - 'a') <= ('z' - 'a');
    }
}
