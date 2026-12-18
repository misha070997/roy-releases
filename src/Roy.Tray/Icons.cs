using static Roy.Tray.Native;

namespace Roy.Tray;

public enum TrayState { Sync, Ok, Error, Offline }

/// <summary>Значки в трее рисуются в памяти: две золотые соты и точка состояния (без файлов .ico).</summary>
internal static unsafe class Icons
{
    private static readonly Dictionary<TrayState, IntPtr> Cache = [];

    public static IntPtr Get(TrayState s)
    {
        if (!Cache.TryGetValue(s, out var h)) Cache[s] = h = Draw(s);
        return h;
    }

    private static IntPtr Draw(TrayState state)
    {
        const int N = 32;
        var (hr, hg, hb) = state switch
        {
            TrayState.Error => (255, 77, 79),
            TrayState.Offline => (150, 156, 168),
            _ => (245, 184, 0),
        };
        (int r, int g, int b)? dot = state switch
        {
            TrayState.Ok => (46, 204, 113),
            TrayState.Error => (255, 77, 79),
            TrayState.Sync => (255, 213, 74),
            _ => null,
        };

        var bi = new BITMAPINFOHEADER { biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = N, biHeight = -N, biPlanes = 1, biBitCount = 32 };
        var color = CreateDIBSection(IntPtr.Zero, ref bi, 0, out var bits, IntPtr.Zero, 0);
        var px = (uint*)bits;

        // Шестиугольники: центры (9,14) и (23,14), «радиус» 7.5; толщина линии ~2.4 px
        var hexes = new[] { Hex(9, 14, 7.6), Hex(23, 14, 7.6) };
        for (var y = 0; y < N; y++)
        for (var x = 0; x < N; x++)
        {
            double cx = x + .5, cy = y + .5, a = 0;
            foreach (var hx in hexes)
            {
                var d = double.MaxValue;
                for (var i = 0; i < 6; i++) d = Math.Min(d, SegDist(cx, cy, hx[i], hx[(i + 1) % 6]));
                a = Math.Max(a, Math.Clamp(1.7 - d, 0, 1));
            }
            int R = hr, G = hg, B = hb;
            if (dot is { } dc)
            {
                var dd = Math.Sqrt((cx - 25) * (cx - 25) + (cy - 25) * (cy - 25));
                var ring = Math.Clamp(7.6 - dd, 0, 1);   // тёмная обводка
                var fill = Math.Clamp(6.2 - dd, 0, 1);
                if (ring > 0)
                {
                    R = (int)(R * (1 - ring) + 10 * ring); G = (int)(G * (1 - ring) + 12 * ring); B = (int)(B * (1 - ring) + 16 * ring);
                    a = Math.Max(a, ring);
                }
                if (fill > 0) { R = (int)(R * (1 - fill) + dc.r * fill); G = (int)(G * (1 - fill) + dc.g * fill); B = (int)(B * (1 - fill) + dc.b * fill); }
            }
            var al = (uint)(a * 255);
            px[y * N + x] = (al << 24) | ((uint)R << 16) | ((uint)G << 8) | (uint)B;
        }

        var mask = CreateBitmap(N, N, 1, 1, IntPtr.Zero);
        var ii = new ICONINFO { fIcon = 1, hbmColor = color, hbmMask = mask };
        var icon = CreateIconIndirect(ref ii);
        DeleteObject(color);
        DeleteObject(mask);
        return icon;
    }

    private static (double X, double Y)[] Hex(double cx, double cy, double r) =>
        Enumerable.Range(0, 6).Select(i => (cx + r * Math.Cos(Math.PI / 3 * i), cy + r * Math.Sin(Math.PI / 3 * i))).ToArray();

    private static double SegDist(double px, double py, (double X, double Y) a, (double X, double Y) b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        var t = Math.Clamp(((px - a.X) * dx + (py - a.Y) * dy) / (dx * dx + dy * dy), 0, 1);
        double qx = a.X + t * dx - px, qy = a.Y + t * dy - py;
        return Math.Sqrt(qx * qx + qy * qy);
    }
}
