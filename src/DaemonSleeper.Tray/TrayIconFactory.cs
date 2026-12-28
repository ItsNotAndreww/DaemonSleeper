using System.Runtime.CompilerServices;

namespace DaemonSleeper.Tray;

internal enum TrayVisualState
{
    Offline,
    Online,
    Attention
}

internal static unsafe class TrayIconFactory
{
    /// <summary>
    /// Renders a crisp, supersampled geometric crescent + standby power HICON matching assets/DaemonSleeper.ico
    /// directly via Win32 DIB sections (zero GDI+ / System.Drawing dependencies, NativeAOT-friendly).
    /// </summary>
    internal static nint CreateTrayIcon(int size, TrayVisualState state)
    {
        size = Math.Clamp(size, 16, 64);

        NativeTrayInterop.BITMAPV5HEADER header = new()
        {
            bV5Size = (uint)Unsafe.SizeOf<NativeTrayInterop.BITMAPV5HEADER>(),
            bV5Width = size,
            bV5Height = -size, // Top-down DIB
            bV5Planes = 1,
            bV5BitCount = 32,
            bV5Compression = NativeTrayInterop.BI_BITFIELDS,
            bV5RedMask = 0x00FF0000,
            bV5GreenMask = 0x0000FF00,
            bV5BlueMask = 0x000000FF,
            bV5AlphaMask = 0xFF000000,
            bV5CSType = NativeTrayInterop.LCS_sRGB
        };

        nint hdc = NativeTrayInterop.GetDC(0);
        nint hColorBitmap = 0;
        nint hMaskBitmap = 0;
        try
        {
            hColorBitmap = NativeTrayInterop.CreateDIBSection(
                hdc,
                ref header,
                NativeTrayInterop.DIB_RGB_COLORS,
                out void* bitsPtr,
                0,
                0);

            if (hColorBitmap == 0 || bitsPtr is null)
            {
                return 0;
            }

            RenderPixels((byte*)bitsPtr, size, state);

            // Supply an explicit zeroed WORD-aligned monochrome AND mask so alpha channel drives transparency cleanly.
            int maskStride = ((size + 15) / 16) * 2;
            int maskBytes = maskStride * size;
            byte* zeroMask = stackalloc byte[maskBytes];
            new Span<byte>(zeroMask, maskBytes).Clear();

            hMaskBitmap = NativeTrayInterop.CreateBitmap(size, size, 1, 1, (nint)zeroMask);
            if (hMaskBitmap == 0)
            {
                return 0;
            }

            NativeTrayInterop.ICONINFO info = new()
            {
                fIcon = 1,
                xHotspot = 0,
                yHotspot = 0,
                hbmMask = hMaskBitmap,
                hbmColor = hColorBitmap
            };

            return NativeTrayInterop.CreateIconIndirect(ref info);
        }
        finally
        {
            if (hMaskBitmap != 0)
            {
                NativeTrayInterop.DeleteObject(hMaskBitmap);
            }

            if (hColorBitmap != 0)
            {
                NativeTrayInterop.DeleteObject(hColorBitmap);
            }

            if (hdc != 0)
            {
                NativeTrayInterop.ReleaseDC(0, hdc);
            }
        }
    }

    private static void RenderPixels(byte* bgra, int size, TrayVisualState state)
    {
        const int ss = 6;
        const float invSs = 1f / ss;
        const float invN = 1f / (ss * ss);

        int idx = 0;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float ar = 0f, ag = 0f, ab = 0f, aa = 0f;
                for (int sy = 0; sy < ss; sy++)
                {
                    float v = (y + (sy + 0.5f) * invSs) / size;
                    for (int sx = 0; sx < ss; sx++)
                    {
                        float u = (x + (sx + 0.5f) * invSs) / size;
                        (float r, float g, float b, float a) = SamplePixel(u, v, size, state);
                        ar += r * a;
                        ag += g * a;
                        ab += b * a;
                        aa += a;
                    }
                }

                float alpha = Math.Clamp(aa * invN, 0f, 1f);
                float rOut = alpha > 1e-5f ? Math.Clamp(ar * invN / alpha, 0f, 1f) : 0f;
                float gOut = alpha > 1e-5f ? Math.Clamp(ag * invN / alpha, 0f, 1f) : 0f;
                float bOut = alpha > 1e-5f ? Math.Clamp(ab * invN / alpha, 0f, 1f) : 0f;

                // Premultiplied BGRA for 32-bit Windows HICON alpha channel
                bgra[idx] = (byte)MathF.Round(bOut * alpha * 255f);
                bgra[idx + 1] = (byte)MathF.Round(gOut * alpha * 255f);
                bgra[idx + 2] = (byte)MathF.Round(rOut * alpha * 255f);
                bgra[idx + 3] = (byte)MathF.Round(alpha * 255f);
                idx += 4;
            }
        }
    }

    private static (float R, float G, float B, float A) SamplePixel(float u, float v, int size, TrayVisualState state)
    {
        float px = u - 0.5f;
        float py = v - 0.5f;
        float aa = 1.15f / size;
        bool small = size <= 24;

        float half = small ? 0.46f : 0.455f;
        float cornerR = small ? 0.19f : 0.185f;
        float dBox = SdRoundedBox(px, py, half, half, cornerR);

        float cr = 0f, cg = 0f, cb = 0f, ca = 0f;
        if (dBox < aa)
        {
            float boxA = 1f - Smoothstep(-aa * 0.5f, aa * 0.5f, dBox);
            float grad = Math.Clamp((v - 0.05f) / 0.90f, 0f, 1f);
            cr = (39f * (1f - grad) + 26f * grad) / 255f;
            cg = (42f * (1f - grad) + 28f * grad) / 255f;
            cb = (48f * (1f - grad) + 32f * grad) / 255f;
            ca = boxA;

            float borderW = size >= 32 ? MathF.Max(0.032f, 1.25f / size) : MathF.Max(0.045f, 1.1f / size);
            float dInner = dBox + borderW;
            if (dInner > -aa)
            {
                float rimA = Smoothstep(-aa * 0.5f, aa * 0.5f, dInner) * boxA;
                float rr = (75f * (1f - grad) + 50f * grad) / 255f;
                float rg = (81f * (1f - grad) + 54f * grad) / 255f;
                float rb = (92f * (1f - grad) + 62f * grad) / 255f;
                (cr, cg, cb, ca) = BlendOver(cr, cg, cb, ca, rr, rg, rb, rimA);
            }
        }

        // Geometric crescent moon matching DaemonSleeper.ico
        float dOuter = SdCircle(u, v, 0.49f, 0.535f, small ? 0.32f : 0.305f);
        float dCutout = SdCircle(u, v, 0.605f, 0.42f, small ? 0.245f : 0.235f);
        float dMoon = MathF.Max(dOuter, -dCutout);
        if (dMoon < aa)
        {
            float moonA = 1f - Smoothstep(-aa * 0.5f, aa * 0.5f, dMoon);
            (float mr, float mg, float mb) = state == TrayVisualState.Offline
                ? (162f / 255f, 168f / 255f, 178f / 255f)
                : (242f / 255f, 245f / 255f, 249f / 255f);
            (cr, cg, cb, ca) = BlendOver(cr, cg, cb, ca, mr, mg, mb, moonA);
        }

        // Power/standby stem tinted cleanly by service health state
        float stemHalfW = small ? 0.055f : 0.046f;
        float dStem = SdSegment(u, v, 0.585f, 0.22f, 0.585f, 0.415f) - stemHalfW;
        if (dStem < aa)
        {
            float stemA = 1f - Smoothstep(-aa * 0.5f, aa * 0.5f, dStem);
            (float sr, float sg, float sb) = state switch
            {
                TrayVisualState.Online => (63f / 255f, 185f / 255f, 80f / 255f),      // #3FB950 Emerald
                TrayVisualState.Attention => (230f / 255f, 165f / 255f, 36f / 255f),  // #E6A524 Amber
                _ => (118f / 255f, 126f / 255f, 138f / 255f)                          // #767E8A Muted Slate
            };
            (cr, cg, cb, ca) = BlendOver(cr, cg, cb, ca, sr, sg, sb, stemA);
        }

        return (cr, cg, cb, ca);
    }

    private static (float R, float G, float B, float A) BlendOver(
        float dr, float dg, float db, float da,
        float sr, float sg, float sb, float sa)
    {
        float outA = sa + da * (1f - sa);
        if (outA <= 1e-6f)
        {
            return (0f, 0f, 0f, 0f);
        }

        float inv = 1f / outA;
        return (
            (sr * sa + dr * da * (1f - sa)) * inv,
            (sg * sa + dg * da * (1f - sa)) * inv,
            (sb * sa + db * da * (1f - sa)) * inv,
            outA);
    }

    private static float Smoothstep(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float SdRoundedBox(float px, float py, float bx, float by, float r)
    {
        float qx = MathF.Abs(px) - bx + r;
        float qy = MathF.Abs(py) - by + r;
        return MathF.Sqrt(MathF.Max(qx, 0f) * MathF.Max(qx, 0f) + MathF.Max(qy, 0f) * MathF.Max(qy, 0f))
               + MathF.Min(MathF.Max(qx, qy), 0f) - r;
    }

    private static float SdCircle(float px, float py, float cx, float cy, float r)
    {
        float dx = px - cx;
        float dy = py - cy;
        return MathF.Sqrt(dx * dx + dy * dy) - r;
    }

    private static float SdSegment(float px, float py, float ax, float ay, float bx, float by)
    {
        float pax = px - ax;
        float pay = py - ay;
        float bax = bx - ax;
        float bay = by - ay;
        float h = Math.Clamp((pax * bax + pay * bay) / (bax * bax + bay * bay), 0f, 1f);
        float dx = pax - bax * h;
        float dy = pay - bay * h;
        return MathF.Sqrt(dx * dx + dy * dy);
    }
}
