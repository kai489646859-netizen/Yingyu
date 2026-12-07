package com.yingyu.player;

import android.app.Activity;
import android.content.ContentValues;
import android.content.Intent;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Canvas;
import android.graphics.ColorSpace;
import android.graphics.Paint;
import android.graphics.Rect;
import android.net.Uri;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.provider.MediaStore;
import android.view.Choreographer;
import android.view.PixelCopy;
import androidx.annotation.RequiresApi;
import com.alexmercerind.media_kit_video.VideoOutput;
import com.alexmercerind.media_kit_video.VideoOutput.FrameSource;
import io.flutter.embedding.engine.FlutterEngine;
import io.flutter.plugin.common.MethodChannel;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.OutputStream;
import java.util.HashMap;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/**
 * WYSIWYG video screenshot bridge:
 * - Preserves full native 4K resolution (up to 4096px edge) without artificial 8MP cap.
 * - Supports optional Flutter danmaku overlay compositing (never includes UI chrome).
 * - Saves PQ/HLG as Ultra HDR when possible, with an sRGB PNG fallback.
 */
final class VideoScreenshotBridge {
    static final int REQUEST = 7106;
    private static final String DIRECTORY = "Pictures/Yingyu";
    private final Activity activity;
    private final MethodChannel channel;
    private final Handler main = new Handler(Looper.getMainLooper());
    private final ExecutorService writer = Executors.newSingleThreadExecutor();
    private MethodChannel.Result pending;
    private File documentSource;
    private volatile boolean closed;

    VideoScreenshotBridge(Activity activity, FlutterEngine engine, NativeHdrBridge hdr) {
        this.activity = activity;
        channel = new MethodChannel(engine.getDartExecutor().getBinaryMessenger(), "yingyu/video_screenshot");
        channel.setMethodCallHandler((call, reply) -> {
            if (!call.method.equals("save")) { reply.notImplemented(); return; }
            if (closed || pending != null) { reply.error("busy", "截图正在保存", null); return; }
            Number owner = call.argument("owner"), token = call.argument("token");
            Number texture = call.argument("texture"), aspect = call.argument("coverAspect");
            String transfer = call.argument("transfer");
            byte[] overlayPng = call.argument("overlayPng");
            boolean nativeHdr = owner != null && token != null;
            FrameSource source = nativeHdr
                    ? hdr.screenshotSource(owner.longValue(), token.longValue())
                    : texture == null ? null : VideoOutput.screenshotSource(texture.longValue());
            if (source == null || !source.surface.isValid() || source.width < 2 || source.height < 2) {
                reply.error("frame", "当前画面尚不可截图", null); return;
            }
            pending = reply;
            // Dart waits for picture writes, including Dolby submission proof
            // when available. Copy from the display on the next frame boundary.
            Choreographer.getInstance().postFrameCallback(frameTime -> {
                if (closed) return;
                if (!source.current.getAsBoolean() || !source.surface.isValid()) {
                    finish(null, null, false, "当前画面尚不可截图");
                    return;
                }
                copy(source, aspect == null ? 0 : aspect.doubleValue(), nativeHdr,
                        transfer == null ? "pq" : transfer, overlayPng);
            });
        });
    }

    static Rect visibleArea(int width, int height, double coverAspect) {
        if (!Double.isFinite(coverAspect) || coverAspect <= 0) return new Rect(0, 0, width, height);
        int cropWidth = Math.max(1, (int)Math.round(Math.min(width, height * coverAspect)));
        int cropHeight = Math.max(1, (int)Math.round(Math.min(height, width / coverAspect)));
        int left = (width - cropWidth) / 2, top = (height - cropHeight) / 2;
        return new Rect(left, top, left + cropWidth, top + cropHeight);
    }

    private void copy(FrameSource source, double coverAspect, boolean hdr, String transfer, byte[] overlayPng) {
        Rect area = visibleArea(source.width, source.height, coverAspect);
        double scale = Math.min(1.0, 4096.0 / Math.max(area.width(), area.height()));
        Bitmap bitmap = null;
        try {
            int width = Math.max(1, (int)Math.round(area.width() * scale));
            int height = Math.max(1, (int)Math.round(area.height() * scale));
            bitmap = hdr && Build.VERSION.SDK_INT >= 34
                    ? HdrScreenshotImage.allocate(width, height, transfer)
                    : Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888);
            Bitmap image = bitmap;
            PixelCopy.request(source.surface, area, image, status -> {
                if (status != PixelCopy.SUCCESS || closed || !source.current.getAsBoolean()) {
                    image.recycle();
                    if (!closed) finish(null, null, false, "未能取得当前视频画面，请重试");
                    return;
                }
                writer.execute(() -> persist(image, source, hdr, transfer, overlayPng));
            }, main);
        } catch (RuntimeException | OutOfMemoryError failure) {
            if (bitmap != null) bitmap.recycle();
            finish(null, null, false, "未能取得当前视频画面，请重试");
        }
    }

    private void persist(Bitmap image, FrameSource source, boolean hdr, String transfer, byte[] overlayPng) {
        File staged = null;
        Bitmap overlay = null;
        Bitmap sdrFallback = null;
        byte[] previewBytes = null;
        boolean savedUltraHdr = false;
        try {
            if (closed || !source.current.getAsBoolean()) throw new IOException();
            if (overlayPng != null && overlayPng.length > 0) {
                overlay = BitmapFactory.decodeByteArray(overlayPng, 0, overlayPng.length);
            }
            String extension = ".png";
            String mime = "image/png";

            if (hdr && Build.VERSION.SDK_INT >= 34 && image.getConfig() == Bitmap.Config.RGBA_F16) {
                File hdrFile = File.createTempFile("player-hdr-", ".jpg", activity.getCacheDir());
                try {
                    try (FileOutputStream output = new FileOutputStream(hdrFile)) {
                        HdrScreenshotImage.writeUltraHdr(image, transfer, output, overlay);
                    }
                    if (HdrScreenshotImage.hasGainmap(hdrFile)) {
                        staged = hdrFile;
                        extension = ".jpg";
                        mime = "image/jpeg";
                        savedUltraHdr = true;
                        previewBytes = buildPreviewFromFile(staged);
                    }
                } catch (Exception ignored) {
                    // Preserve a usable SDR export if the HDR encoder is unavailable.
                } finally {
                    if (staged != hdrFile) hdrFile.delete();
                }
            }

            if (staged == null) {
                // WYSIWYG sRGB PNG (handles SDR, Android < 34 HDR, and Ultra HDR fallback seamlessly).
                sdrFallback = image.getConfig() == Bitmap.Config.RGBA_F16
                        ? HdrScreenshotImage.toWysiwygSrgb(image, transfer)
                        : image;
                if (overlay != null) {
                    Bitmap mutable = sdrFallback.isMutable()
                            ? sdrFallback
                            : sdrFallback.copy(Bitmap.Config.ARGB_8888, true);
                    if (mutable != sdrFallback && sdrFallback != image) sdrFallback.recycle();
                    sdrFallback = mutable;
                    Canvas canvas = new Canvas(sdrFallback);
                    canvas.drawBitmap(overlay, null,
                            new Rect(0, 0, sdrFallback.getWidth(), sdrFallback.getHeight()), null);
                }
                staged = File.createTempFile("player-frame-", ".png", activity.getCacheDir());
                try (FileOutputStream output = new FileOutputStream(staged)) {
                    if (!sdrFallback.compress(Bitmap.CompressFormat.PNG, 100, output)) throw new IOException();
                }
                previewBytes = buildPreviewFromBitmap(sdrFallback);
            }

            if (closed || !source.current.getAsBoolean()) throw new IOException();
            String name = "Yingyu-" + System.currentTimeMillis() + "-" + UUID.randomUUID().toString().substring(0, 8) + extension;
            if (Build.VERSION.SDK_INT >= 29) {
                saveToPhotos(staged, source, name, mime);
                byte[] thumb = previewBytes;
                boolean ultra = savedUltraHdr;
                main.post(() -> finish(DIRECTORY, thumb, ultra, null));
            } else {
                File file = staged;
                main.post(() -> pickDocument(file, name, source));
                staged = null; // The document picker owns the staged file.
            }
        } catch (Exception | OutOfMemoryError failure) {
            main.post(() -> finish(null, null, false, "截图保存失败，请重试"));
        } finally {
            if (staged != null) staged.delete();
            if (overlay != null && !overlay.isRecycled()) overlay.recycle();
            if (sdrFallback != null && sdrFallback != image && !sdrFallback.isRecycled()) sdrFallback.recycle();
            if (!image.isRecycled()) image.recycle();
        }
    }

    private static byte[] buildPreviewFromBitmap(Bitmap bitmap) {
        try {
            int maxDim = 320;
            double s = Math.min(1.0, (double)maxDim / Math.max(bitmap.getWidth(), bitmap.getHeight()));
            int tw = Math.max(1, (int)Math.round(bitmap.getWidth() * s));
            int th = Math.max(1, (int)Math.round(bitmap.getHeight() * s));
            // The player card is SDR UI. Convert from the saved image's gamut
            // into an actual sRGB destination before writing its thumbnail.
            Bitmap scaled = Bitmap.createBitmap(tw, th, Bitmap.Config.ARGB_8888);
            try {
                new Canvas(scaled).drawBitmap(bitmap, null, new Rect(0, 0, tw, th),
                        new Paint(Paint.FILTER_BITMAP_FLAG));
                ByteArrayOutputStream out = new ByteArrayOutputStream();
                scaled.compress(Bitmap.CompressFormat.JPEG, 82, out);
                return out.toByteArray();
            } finally {
                scaled.recycle();
            }
        } catch (Exception ignored) {
            return null;
        }
    }

    private static byte[] buildPreviewFromFile(File file) {
        try {
            BitmapFactory.Options opts = new BitmapFactory.Options();
            opts.inSampleSize = 4;
            if (Build.VERSION.SDK_INT >= 26) {
                opts.inPreferredColorSpace = ColorSpace.get(ColorSpace.Named.SRGB);
            }
            Bitmap decoded = BitmapFactory.decodeFile(file.getAbsolutePath(), opts);
            if (decoded == null) return null;
            try {
                if (Build.VERSION.SDK_INT >= 34) decoded.setGainmap(null);
                return buildPreviewFromBitmap(decoded);
            } finally {
                decoded.recycle();
            }
        } catch (Exception ignored) {
            return null;
        }
    }

    @RequiresApi(29)
    private void saveToPhotos(File staged, FrameSource source, String name, String mime) throws IOException {
        var resolver = activity.getContentResolver();
        ContentValues details = new ContentValues();
        details.put(MediaStore.Images.Media.DISPLAY_NAME, name);
        details.put(MediaStore.Images.Media.MIME_TYPE, mime);
        details.put(MediaStore.Images.Media.RELATIVE_PATH, DIRECTORY);
        details.put(MediaStore.Images.Media.IS_PENDING, 1);
        Uri uri = resolver.insert(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, details);
        if (uri == null) throw new IOException();
        boolean published = false;
        try {
            copyFile(staged, uri);
            if (closed || !source.current.getAsBoolean()) throw new IOException();
            ContentValues complete = new ContentValues();
            complete.put(MediaStore.Images.Media.IS_PENDING, 0);
            published = resolver.update(uri, complete, null, null) == 1;
            if (!published) throw new IOException();
        } finally {
            if (!published) resolver.delete(uri, null, null);
        }
    }

    private void pickDocument(File source, String name, FrameSource frame) {
        if (closed || !frame.current.getAsBoolean()) {
            source.delete();
            if (!closed) finish(null, null, false, "播放画面已切换，请重新截图");
            return;
        }
        documentSource = source;
        try {
            activity.startActivityForResult(new Intent(Intent.ACTION_CREATE_DOCUMENT)
                    .addCategory(Intent.CATEGORY_OPENABLE).setType("image/png")
                    .putExtra(Intent.EXTRA_TITLE, name), REQUEST);
        } catch (RuntimeException error) {
            documentSource = null;
            source.delete();
            finish(null, null, false, "无法打开截图保存位置");
        }
    }

    void document(int result, Intent data) {
        File staged = documentSource;
        documentSource = null;
        if (staged == null) return;
        Uri destination = result == Activity.RESULT_OK && data != null ? data.getData() : null;
        if (destination == null) {
            staged.delete();
            finish(null, null, false, null);
            return;
        }
        writer.execute(() -> {
            String failure = null;
            try {
                copyFile(staged, destination);
            } catch (Exception error) {
                failure = "截图保存失败，请重试";
            } finally {
                staged.delete();
            }
            String outcome = failure;
            main.post(() -> finish(outcome == null ? "" : null, null, false, outcome));
        });
    }

    private void copyFile(File source, Uri destination) throws IOException {
        try (FileInputStream input = new FileInputStream(source);
             OutputStream output = activity.getContentResolver().openOutputStream(destination, "wt")) {
            if (output == null) throw new IOException();
            byte[] buffer = new byte[32768];
            for (int count; (count = input.read(buffer)) != -1;) output.write(buffer, 0, count);
        }
    }

    private void finish(String location, byte[] preview, boolean ultraHdr, String error) {
        MethodChannel.Result reply = pending;
        pending = null;
        if (closed || reply == null) return;
        if (error == null) {
            Map<String, Object> result = new HashMap<>();
            result.put("location", location == null ? "" : location);
            result.put("ultraHdr", ultraHdr);
            if (preview != null) result.put("preview", preview);
            reply.success(result);
        } else {
            reply.error("screenshot", error, null);
        }
    }

    void close() {
        closed = true;
        channel.setMethodCallHandler(null);
        pending = null;
        if (documentSource != null) documentSource.delete();
        documentSource = null;
        writer.shutdown();
    }
}
