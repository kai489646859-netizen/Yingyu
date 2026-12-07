package com.yingyu.player;

import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Canvas;
import android.graphics.ColorSpace;
import android.graphics.Rect;
import android.graphics.Gainmap;
import android.util.Half;
import androidx.annotation.RequiresApi;
import java.io.File;
import java.io.IOException;
import java.io.OutputStream;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;

/**
 * Converts BT.2020 PQ / HLG presentation pixels into either:
 * 1. Android 14+ Ultra HDR JPEG with a BT.2020 SDR base and a gain map, or
 * 2. A color-converted sRGB PNG when Ultra HDR is unavailable.
 */
final class HdrScreenshotImage {
    private static final int ONE_HALF = 0x3c00;
    private static final float[] PQ = pqLevels();
    private static final float[] HLG = hlgLevels();
    private static final int[] BT2020_BYTES = encodingLevels(false);
    private static final int[] SRGB_BYTES = encodingLevels(true);

    private HdrScreenshotImage() {}

    @RequiresApi(34)
    static Bitmap allocate(int width, int height, String transfer) {
        ColorSpace.Named cs = "hlg".equalsIgnoreCase(transfer)
                ? ColorSpace.Named.BT2020_HLG
                : ColorSpace.Named.BT2020_PQ;
        return Bitmap.createBitmap(width, height, Bitmap.Config.RGBA_F16, false, ColorSpace.get(cs));
    }

    /** SDR export with a shared highlight shoulder and conversion to sRGB primaries. */
    static Bitmap toWysiwygSrgb(Bitmap source, String transfer) {
        if (source.getConfig() != Bitmap.Config.RGBA_F16) {
            return source.copy(Bitmap.Config.ARGB_8888, true);
        }
        int width = source.getWidth(), height = source.getHeight(), stride = source.getRowBytes();
        var pixels = ByteBuffer.allocateDirect(source.getByteCount()).order(ByteOrder.nativeOrder());
        source.copyPixelsToBuffer(pixels);
        float[] lut = "hlg".equalsIgnoreCase(transfer) ? HLG : PQ;

        float[] scales = new float[ONE_HALF + 1];
        for (int i = 0; i < scales.length; i++) scales[i] = sdrScale(lut[i]);

        Bitmap out = Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888);
        int[] row = new int[width];
        for (int y = 0; y < height; y++) {
            for (int x = 0; x < width; x++) {
                int offset = y * stride + x * 8;
                int r = clampCode(pixels, offset);
                int g = clampCode(pixels, offset + 2);
                int b = clampCode(pixels, offset + 4);
                float scale = scales[Math.max(r, Math.max(g, b))];
                row[x] = packSrgb(lut[r] * scale, lut[g] * scale, lut[b] * scale);
            }
            out.setPixels(row, 0, width, 0, y, width, 1);
        }
        return out;
    }

    @RequiresApi(34)
    static void writeUltraHdr(Bitmap source, String transfer, OutputStream output, Bitmap overlay) throws IOException {
        int width = source.getWidth(), height = source.getHeight(), stride = source.getRowBytes();
        var pixels = ByteBuffer.allocateDirect(source.getByteCount()).order(ByteOrder.nativeOrder());
        source.copyPixelsToBuffer(pixels);
        float[] lut = "hlg".equalsIgnoreCase(transfer) ? HLG : PQ;

        int peak = 0;
        for (int y = 0; y < height; y++) {
            for (int x = 0; x < width; x++) {
                int offset = y * stride + x * 8;
                peak = Math.max(peak, Math.max(clampCode(pixels, offset),
                        Math.max(clampCode(pixels, offset + 2), clampCode(pixels, offset + 4))));
            }
        }
        // Improve the SDR rendition with a shared RGB scale. The signed gain
        // reverses the SDR shadow lift as well as the highlight compression.
        float maximum = lut[peak];
        float ratioMin = 1.0f / sdrScale(0);
        float ratioMax = Math.max(1.01f, 1.0f / sdrScale(maximum));
        float[] scales = new float[peak + 1];
        int[] gainLevels = new int[peak + 1];
        double logMin = Math.log(ratioMin);
        double logRange = Math.log(ratioMax) - logMin;
        int unityGain = gainLevel(1, logMin, logRange);
        for (int i = 0; i <= peak; i++) {
            scales[i] = sdrScale(lut[i]);
            gainLevels[i] = gainLevel(scales[i], logMin, logRange);
        }

        Bitmap base = Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888);
        Bitmap gain = null;
        Bitmap scaledOverlay = overlay;
        try {
            gain = Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888);
            if (overlay != null && (overlay.getWidth() != width || overlay.getHeight() != height)) {
                scaledOverlay = Bitmap.createScaledBitmap(overlay, width, height, true);
            }
            int[] overlayRow = overlay == null ? null : new int[width];
            int[] baseRow = new int[width], gainRow = new int[width];
            for (int y = 0; y < height; y++) {
                if (scaledOverlay != null) {
                    scaledOverlay.getPixels(overlayRow, 0, width, 0, y, width, 1);
                }
                for (int x = 0; x < width; x++) {
                    int offset = y * stride + x * 8;
                    int r = clampCode(pixels, offset);
                    int g = clampCode(pixels, offset + 2);
                    int b = clampCode(pixels, offset + 4);
                    int brightest = Math.max(r, Math.max(g, b));
                    float scale = scales[brightest];
                    baseRow[x] = color(encode(lut[r] * scale, BT2020_BYTES),
                            encode(lut[g] * scale, BT2020_BYTES),
                            encode(lut[b] * scale, BT2020_BYTES));
                    // Keep opaque overlay colors unchanged by HDR recovery.
                    int alpha = overlayRow == null ? 0 : overlayRow[x] >>> 24;
                    int gainByte = (gainLevels[brightest] * (255 - alpha) + unityGain * alpha + 127) / 255;
                    gainRow[x] = color(gainByte, gainByte, gainByte);
                }
                base.setPixels(baseRow, 0, width, 0, y, width, 1);
                gain.setPixels(gainRow, 0, width, 0, y, width, 1);
            }
            // The packed channels already use BT.2020. Tag them before
            // Canvas converts and composites the sRGB overlay into the base.
            base.setColorSpace(ColorSpace.get(ColorSpace.Named.BT2020));
            if (scaledOverlay != null) {
                new Canvas(base).drawBitmap(scaledOverlay, null, new Rect(0, 0, width, height), null);
            }
            Gainmap map = new Gainmap(gain);
            map.setRatioMin(ratioMin, ratioMin, ratioMin);
            map.setRatioMax(ratioMax, ratioMax, ratioMax);
            map.setGamma(1, 1, 1);
            map.setEpsilonSdr(0, 0, 0);
            map.setEpsilonHdr(0, 0, 0);
            map.setMinDisplayRatioForHdrTransition(1);
            map.setDisplayRatioForFullHdr(ratioMax);
            base.setGainmap(map);
            if (!base.compress(Bitmap.CompressFormat.JPEG, 95, output)) throw new IOException();
        } finally {
            base.recycle();
            if (gain != null) gain.recycle();
            if (scaledOverlay != null && scaledOverlay != overlay) scaledOverlay.recycle();
        }
    }

    @RequiresApi(34)
    static boolean hasGainmap(File file) {
        BitmapFactory.Options options = new BitmapFactory.Options();
        options.inSampleSize = 8;
        Bitmap decoded = BitmapFactory.decodeFile(file.getAbsolutePath(), options);
        if (decoded == null) return false;
        try {
            if (!decoded.hasGainmap()) return false;
            decoded.getGainmap().getGainmapContents().recycle();
            return true;
        } finally {
            decoded.recycle();
        }
    }

    /** Safely clamp IEEE 754 half-float pixels to [0.0, 1.0] without throwing on specular overshoot. */
    private static int clampCode(ByteBuffer pixels, int offset) {
        int level = pixels.getShort(offset) & 0xffff;
        if ((level & 0x8000) != 0) return 0; // Negative or -0.0 -> 0.
        if (level > ONE_HALF) return ONE_HALF; // Clamp >1.0 overshoot cleanly instead of failing.
        return level;
    }

    static float sdrScale(float peak) {
        // A soft toe boosts near-black detail without raising the black floor.
        // The toe joins the unchanged midtones with a continuous slope.
        final float toe = 0.10f;
        if (peak < toe) {
            float weight = 1.0f - peak / toe;
            return 1.0f + 1.5f * weight * weight;
        }
        // The shoulder approaches SDR white without clipping.
        final float knee = 0.75f;
        if (peak <= knee) return 1f;
        float above = peak - knee;
        float headroom = 1f - knee;
        return (knee + headroom * above / (above + headroom)) / peak;
    }

    static int gainLevel(float sdrScale, double logMin, double logRange) {
        int value = (int)Math.round(255.0 * (-Math.log(sdrScale) - logMin) / logRange);
        return Math.max(0, Math.min(255, value));
    }

    private static int packSrgb(float r, float g, float b) {
        float red = 1.660491f * r - 0.587641f * g - 0.072850f * b;
        float green = -0.124550f * r + 1.132900f * g - 0.008349f * b;
        float blue = -0.018151f * r - 0.100579f * g + 1.118730f * b;
        // Bring out-of-gamut colors toward equal-luminance gray instead of
        // clipping each channel independently.
        float gray = 0.2627f * r + 0.6780f * g + 0.0593f * b;
        float min = Math.min(red, Math.min(green, blue));
        float max = Math.max(red, Math.max(green, blue));
        float saturation = 1f;
        if (min < 0f) saturation = gray / (gray - min);
        if (max > 1f) saturation = Math.min(saturation, (1f - gray) / (max - gray));
        return color(encode(gray + (red - gray) * saturation, SRGB_BYTES),
                encode(gray + (green - gray) * saturation, SRGB_BYTES),
                encode(gray + (blue - gray) * saturation, SRGB_BYTES));
    }

    private static int encode(float value, int[] levels) {
        int last = levels.length - 1;
        return levels[Math.max(0, Math.min(last, Math.round(value * last)))];
    }

    private static int[] encodingLevels(boolean srgb) {
        int[] levels = new int[65536];
        for (int i = 0; i < levels.length; i++) {
            float linear = (float)i / (levels.length - 1);
            levels[i] = srgb ? srgbByte(linear) : bt2020(linear);
        }
        return levels;
    }

    private static float[] pqLevels() {
        float[] levels = new float[ONE_HALF + 1];
        for (int i = 0; i < levels.length; i++) levels[i] = pq(Half.toFloat((short)i));
        return levels;
    }

    private static float[] hlgLevels() {
        float[] levels = new float[ONE_HALF + 1];
        for (int i = 0; i < levels.length; i++) levels[i] = hlg(Half.toFloat((short)i));
        return levels;
    }

    static float pq(float signal) {
        double power = Math.pow(Math.max(0.0, signal), 32.0 / 2523.0);
        return (float)(10000.0 / 203.0 * Math.pow(Math.max(0, power - 3424.0 / 4096.0)
                / (2413.0 / 128.0 - 2392.0 / 128.0 * power), 16384.0 / 2610.0));
    }

    static float hlg(float e) {
        double v = Math.max(0.0, Math.min(1.0, e));
        double scene = v <= 0.5
                ? (v * v) / 3.0
                : (Math.exp((v - 0.55991073) / 0.17883277) + 0.28466892) / 12.0;
        // Scale HLG nominal 1000-nit reference relative to 203-nit diffuse white (~4.9x).
        return (float)(scene * 4.926);
    }

    private static int srgbByte(float linear) {
        double encoded = linear <= 0.0031308
                ? 12.92 * linear
                : 1.055 * Math.pow(linear, 1.0 / 2.4) - 0.055;
        return Math.max(0, Math.min(255, (int)Math.round(255.0 * encoded)));
    }

    private static int bt2020(float linear) {
        double encoded = linear < .0180539685 ? 4.5 * linear
                : 1.0992968268 * Math.pow(linear, .45) - .0992968268;
        return Math.max(0, Math.min(255, (int)Math.round(255.0 * encoded)));
    }

    private static int color(int red, int green, int blue) {
        return 0xff000000 | red << 16 | green << 8 | blue;
    }
}
