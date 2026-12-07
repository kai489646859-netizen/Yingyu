package com.yingyu.player;

import android.Manifest;
import android.app.ActivityManager;
import android.app.PictureInPictureParams;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
import android.content.pm.PackageManager;
import android.media.AudioDeviceCallback;
import android.media.AudioDeviceInfo;
import android.media.AudioManager;
import android.net.ConnectivityManager;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.content.res.Configuration;
import android.util.DisplayMetrics;
import android.util.Rational;
import android.provider.Settings;
import android.view.WindowManager;
import android.view.Display;
import androidx.annotation.NonNull;
import java.util.ArrayList;
import java.util.HashMap;
import io.flutter.embedding.android.FlutterActivity;
import io.flutter.embedding.engine.FlutterEngine;
import io.flutter.plugin.common.MethodChannel;

/** Android device integration uses AudioManager's documented focus and route APIs. */
public class MainActivity extends FlutterActivity {
    private AudioManager audio;
    private PlaybackAudioFocus playbackFocus;
    private MethodChannel channel;
    private boolean watching;
    private boolean inPip;
    private Float brightnessBeforeGesture;
    private DiscBridge discBridge;
    private LogExportBridge logExport;
    private SubtitleImportBridge subtitleImport;
    private TranslationBridge translation;
    private PlayerStatusBridge playerStatus;
    private PlaybackNetworkBridge playbackNetwork;
    private PlaybackFrameRateBridge frameRate;
    private NativeHdrBridge nativeHdr;
    private VideoScreenshotBridge videoScreenshot;
    private MediaControlBridge mediaControl;
    private AppUpdateBridge appUpdate;
    private MethodChannel orientationChannel;
    private MethodChannel storageChannel;
    private static final int STORAGE_PERMISSION_REQUEST = 4091;
    private MethodChannel.Result pendingPermissionResult;
    private final OrientationController orientation = new OrientationController();
    private Integer rotationAnimationBeforeExit;
    private Long rotationExitOwner;
    private boolean phoneDisplay() {
        DisplayMetrics metrics = new DisplayMetrics();
        getWindowManager().getDefaultDisplay().getRealMetrics(metrics);
        float shortest = Math.min(metrics.widthPixels, metrics.heightPixels) / metrics.density;
        return shortest > 0 && shortest < 600;
    }
    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        applyOrientation();
    }
    @SuppressWarnings("deprecation")
    private void applyOrientation() {
        DisplayMetrics metrics = new DisplayMetrics();
        // Full display metrics avoid classifying a landscape phone or split-screen tablet by window width.
        getWindowManager().getDefaultDisplay().getRealMetrics(metrics);
        float shortest = Math.min(metrics.widthPixels, metrics.heightPixels) / metrics.density;
        int requested = orientation.requested(shortest);
        if (getRequestedOrientation() != requested) setRequestedOrientation(requested);
    }
    @Override public void onConfigurationChanged(@NonNull Configuration config) {
        super.onConfigurationChanged(config);
        applyOrientation();
    }
    private final BroadcastReceiver noisy = new BroadcastReceiver() {
        @Override public void onReceive(Context context, Intent intent) { interrupt("耳机已断开"); }
    };
    private final AudioDeviceCallback devices = new AudioDeviceCallback() {
        @Override public void onAudioDevicesAdded(AudioDeviceInfo[] added) {
            if (nativeHdr != null) nativeHdr.changed("audio");
        }
        @Override public void onAudioDevicesRemoved(AudioDeviceInfo[] removed) {
            if (nativeHdr != null) nativeHdr.changed("audio");
            for (AudioDeviceInfo device : removed) {
                if (device.isSink()) { interrupt("音频输出设备已断开"); return; }
            }
        }
    };
    private void interrupt(String reason) {
        if (watching && channel != null) runOnUiThread(() -> channel.invokeMethod("interruption", reason));
    }
    @Override public void configureFlutterEngine(@NonNull FlutterEngine engine) {
        super.configureFlutterEngine(engine);
        orientationChannel = new MethodChannel(engine.getDartExecutor().getBinaryMessenger(), "yingyu/orientation");
        orientationChannel.setMethodCallHandler((call, result) -> {
            if (call.method.equals("finishExit")) {
                Number finishingOwner = call.argument("owner");
                if (rotationAnimationBeforeExit != null && !orientation.hasPlayers()
                        && finishingOwner != null && rotationExitOwner != null
                        && finishingOwner.longValue() == rotationExitOwner.longValue()) {
                    WindowManager.LayoutParams attributes = getWindow().getAttributes();
                    attributes.rotationAnimation = rotationAnimationBeforeExit;
                    getWindow().setAttributes(attributes);
                    rotationAnimationBeforeExit = null;
                    rotationExitOwner = null;
                }
                result.success(null);
                return;
            }
            if (!call.method.equals("player")) { result.notImplemented(); return; }
            Number owner = call.argument("owner");
            Boolean active = call.argument("active");
            if (owner == null || active == null) { result.error("orientation", "缺少播放页面标识", null); return; }
            try {
                orientation.update(owner.longValue(), active);
                // Only the release transition: retain each device's direction
                // policy, but do not animate a landscape browser underneath it.
                if (!active && !orientation.hasPlayers()) {
                    WindowManager.LayoutParams attributes = getWindow().getAttributes();
                    if (rotationAnimationBeforeExit == null) rotationAnimationBeforeExit = attributes.rotationAnimation;
                    rotationExitOwner = owner.longValue();
                    attributes.rotationAnimation = WindowManager.LayoutParams.ROTATION_ANIMATION_JUMPCUT;
                    getWindow().setAttributes(attributes);
                } else if (active && rotationAnimationBeforeExit != null) {
                    WindowManager.LayoutParams attributes = getWindow().getAttributes();
                    attributes.rotationAnimation = rotationAnimationBeforeExit;
                    getWindow().setAttributes(attributes);
                    rotationAnimationBeforeExit = null;
                    rotationExitOwner = null;
                }
                applyOrientation();
                HashMap<String, Object> policy = new HashMap<>();
                policy.put("phone", phoneDisplay());
                result.success(policy);
            } catch (RuntimeException error) { result.error("orientation", "屏幕方向设置失败", null); }
        });
        translation = new TranslationBridge(this, engine);
        playerStatus = new PlayerStatusBridge(this, engine);
        playbackNetwork = new PlaybackNetworkBridge(this, engine);
        frameRate = new PlaybackFrameRateBridge(getWindow());
        nativeHdr = new NativeHdrBridge(this, engine);
        videoScreenshot = new VideoScreenshotBridge(this, engine, nativeHdr);
        mediaControl = new MediaControlBridge(this, engine);
        appUpdate = new AppUpdateBridge(this, engine);
        discBridge = new DiscBridge(engine);
        logExport = new LogExportBridge(this, engine);
        subtitleImport = new SubtitleImportBridge(this, engine);
        audio = (AudioManager) getSystemService(AUDIO_SERVICE);
        playbackFocus = new PlaybackAudioFocus(audio, kind -> {
            if (watching && channel != null) channel.invokeMethod("audioFocus", kind);
        });
        channel = new MethodChannel(engine.getDartExecutor().getBinaryMessenger(), "yingyu/device");
        channel.setMethodCallHandler((call, result) -> {
            try {
                switch (call.method) {
                    case "identity": {
                        // Public build & hardware declarations only; never a serial, hostname or inferred retail name.
                        HashMap<String, Object> identity = new HashMap<>();
                        identity.put("manufacturer", Build.MANUFACTURER);
                        identity.put("brand", Build.BRAND);
                        identity.put("model", Build.MODEL);
                        identity.put("androidRelease", Build.VERSION.RELEASE);
                        identity.put("sdk", Build.VERSION.SDK_INT);
                        if (Build.VERSION.SDK_INT >= 31) {
                            identity.put("soc", Build.SOC_MODEL);
                        }
                        identity.put("hardware", Build.HARDWARE);
                        if (Build.SUPPORTED_ABIS != null && Build.SUPPORTED_ABIS.length > 0) {
                            identity.put("abi", Build.SUPPORTED_ABIS[0]);
                        }
                        try {
                            ActivityManager am = (ActivityManager) getSystemService(ACTIVITY_SERVICE);
                            if (am != null) {
                                ActivityManager.MemoryInfo mem = new ActivityManager.MemoryInfo();
                                am.getMemoryInfo(mem);
                                if (mem.totalMem > 0) {
                                    identity.put("totalRamMiB", (int) (mem.totalMem / (1024L * 1024L)));
                                    identity.put("lowMemory", mem.lowMemory);
                                }
                            }
                        } catch (RuntimeException ignored) {}
                        try {
                            Display display = getWindow().getDecorView().getDisplay();
                            if (display != null) {
                                Display.Mode mode = display.getMode();
                                identity.put("screenWidth", mode.getPhysicalWidth());
                                identity.put("screenHeight", mode.getPhysicalHeight());
                                identity.put("refreshHz", (double) mode.getRefreshRate());
                                float maxHz = mode.getRefreshRate();
                                for (Display.Mode supported : display.getSupportedModes()) {
                                    if (supported.getPhysicalWidth() == mode.getPhysicalWidth()
                                            && supported.getPhysicalHeight() == mode.getPhysicalHeight()) {
                                        maxHz = Math.max(maxHz, supported.getRefreshRate());
                                    }
                                }
                                identity.put("maxRefreshHz", (double) maxHz);
                                java.util.ArrayList<Integer> hdr = new java.util.ArrayList<>();
                                @SuppressWarnings("deprecation")
                                int[] types = Build.VERSION.SDK_INT >= 34
                                        ? mode.getSupportedHdrTypes()
                                        : display.getHdrCapabilities().getSupportedHdrTypes();
                                if (display.isHdr() && types != null) {
                                    for (int type : types) {
                                        if (!hdr.contains(type)) hdr.add(type);
                                    }
                                }
                                identity.put("hdrTypes", hdr);
                            }
                            DisplayMetrics metrics = getResources().getDisplayMetrics();
                            if (metrics != null && metrics.density > 0) {
                                identity.put("density", (double) metrics.density);
                            }
                        } catch (RuntimeException ignored) {}
                        result.success(identity);
                        break;
                    }
                    case "previousExit": result.success(ProcessExit.read(this)); break;
                    case "anrTrace": AnrTrace.readAsync(getApplicationContext(), result); break;
                    case "nativeCrashTrace": NativeCrash.readAsync(getApplicationContext(), result); break;
                    case "playbackRate": {
                        Number owner = call.argument("owner");
                        Number fps = call.argument("fps"), speed = call.argument("speed");
                        boolean active = watching && Boolean.TRUE.equals(call.argument("active"));
                        result.success(frameRate.update(owner == null ? 0 : owner.longValue(),
                                fps == null ? 0 : fps.doubleValue(), speed == null ? 1 : speed.doubleValue(),
                                active, Boolean.TRUE.equals(call.argument("retire"))));
                        break;
                    }
                    case "displayRates": {
                        // Read-only values: the app's refresh rate can differ
                        // from the physical mode under Android frame-rate overrides.
                        HashMap<String, Object> rates = new HashMap<>();
                        Display display = getWindow().getDecorView().getDisplay();
                        if (display != null) {
                            Display.Mode mode = display.getMode();
                            rates.put("appHz", (double)display.getRefreshRate());
                            rates.put("modeHz", (double)mode.getRefreshRate());
                            float maximum = mode.getRefreshRate();
                            for (Display.Mode supported : display.getSupportedModes()) {
                                if (supported.getPhysicalWidth() == mode.getPhysicalWidth()
                                        && supported.getPhysicalHeight() == mode.getPhysicalHeight()) {
                                    maximum = Math.max(maximum, supported.getRefreshRate());
                                }
                            }
                            rates.put("maximumHz", (double)maximum);
                        }
                        result.success(rates); break;
                    }
                    case "playbackNetwork": {
                        ConnectivityManager connectivity = (ConnectivityManager)getSystemService(CONNECTIVITY_SERVICE);
                        Network active = connectivity.getActiveNetwork();
                        NetworkCapabilities capabilities = active == null ? null : connectivity.getNetworkCapabilities(active);
                        String state = capabilities == null ? "unknown"
                            : capabilities.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) ? "mobile"
                            : !capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED) ? "metered"
                            : "unmetered";
                        // Inspect only the active route, never a SIM or a Wi-Fi
                        // icon. VPNs that may use metered data require consent.
                        result.success(state); break;
                    }
                    case "resourceDiagnostics":
                        result.success(ResourceDiagnostics.sample(this)); break;
                    case "memory": {
                        ActivityManager.MemoryInfo info = new ActivityManager.MemoryInfo();
                        ((ActivityManager)getSystemService(ACTIVITY_SERVICE)).getMemoryInfo(info);
                        HashMap<String, Object> values = new HashMap<>();
                        values.put("total", info.totalMem); values.put("available", info.availMem);
                        result.success(values); break;
                    }
                    case "focus":
                        watching = true;
                        result.success(playbackFocus.acquire()); break;
                    case "release":
                        watching = false;
                        if (frameRate != null) frameRate.close();
                        playbackFocus.release();
                        getWindow().clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
                        // A video that never changed window brightness must not
                        // issue a brightness override/reset while leaving.
                        if (brightnessBeforeGesture != null) {
                            setBrightness(brightnessBeforeGesture);
                            brightnessBeforeGesture = null;
                        }
                        result.success(null); break;
                    case "awake":
                        if (Boolean.TRUE.equals(call.arguments)) getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
                        else getWindow().clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
                        result.success(null); break;
                    case "levels": {
                        HashMap<String, Object> levels = new HashMap<>();
                        levels.put("volume", (double)audio.getStreamVolume(AudioManager.STREAM_MUSIC) / Math.max(1, audio.getStreamMaxVolume(AudioManager.STREAM_MUSIC)));
                        float brightness = getWindow().getAttributes().screenBrightness;
                        int systemBrightness = Settings.System.getInt(getContentResolver(), Settings.System.SCREEN_BRIGHTNESS, 128);
                        levels.put("windowBrightness", (double)brightness);
                        levels.put("systemBrightness", systemBrightness);
                        levels.put("automaticBrightness", Settings.System.getInt(getContentResolver(), Settings.System.SCREEN_BRIGHTNESS_MODE, 0) == Settings.System.SCREEN_BRIGHTNESS_MODE_AUTOMATIC);
                        if (brightness < 0) brightness = systemBrightness / 255f;
                        levels.put("brightness", (double)brightness);
                        result.success(levels); break;
                    }
                    case "brightness":
                        if (brightnessBeforeGesture == null) brightnessBeforeGesture = getWindow().getAttributes().screenBrightness;
                        setBrightness(((Number)call.arguments).floatValue()); result.success(null); break;
                    case "volume":
                        double value = Math.max(0, Math.min(1, ((Number)call.arguments).doubleValue()));
                        audio.setStreamVolume(AudioManager.STREAM_MUSIC, (int)Math.round(value * audio.getStreamMaxVolume(AudioManager.STREAM_MUSIC)), 0);
                        result.success(null); break;
                    case "enterPictureInPicture": {
                        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) {
                            result.success(false);
                            break;
                        }
                        double ratio = 16.0 / 9.0;
                        if (call.arguments instanceof Number) {
                            double raw = ((Number)call.arguments).doubleValue();
                            if (Double.isFinite(raw) && raw > 0.42 && raw < 2.38) {
                                ratio = raw;
                            }
                        }
                        int numerator = Math.max(100, Math.min(2380, (int)Math.round(ratio * 1000.0)));
                        PictureInPictureParams params = new PictureInPictureParams.Builder()
                                .setAspectRatio(new Rational(numerator, 1000))
                                .build();
                        boolean entered = enterPictureInPictureMode(params);
                        inPip = entered;
                        result.success(entered);
                        break;
                    }
                    default: result.notImplemented();
                }
            } catch (Exception exception) { result.error("device", "设备操作失败", null); }
        });
        if (Build.VERSION.SDK_INT >= 33) registerReceiver(noisy, new IntentFilter(AudioManager.ACTION_AUDIO_BECOMING_NOISY), Context.RECEIVER_NOT_EXPORTED);
        else registerReceiver(noisy, new IntentFilter(AudioManager.ACTION_AUDIO_BECOMING_NOISY));
        audio.registerAudioDeviceCallback(devices, null);
        storageChannel = new MethodChannel(engine.getDartExecutor().getBinaryMessenger(), "yingyu/storage");
        storageChannel.setMethodCallHandler((call, result) -> {
            switch (call.method) {
                case "space":
                    try {
                        String path = call.argument("path");
                        java.io.File target = (path != null && !path.isEmpty()) ? new java.io.File(path) : getFilesDir();
                        if (!target.exists()) target = getFilesDir();
                        android.os.StatFs stat = new android.os.StatFs(target.getAbsolutePath());
                        HashMap<String, Object> out = new HashMap<>();
                        out.put("availableBytes", stat.getAvailableBytes());
                        out.put("totalBytes", stat.getTotalBytes());
                        result.success(out);
                    } catch (Exception e) {
                        result.success(null);
                    }
                    break;
                case "permissionStatus":
                    result.success(storagePermissionMap());
                    break;
                case "requestPermissions": {
                    ArrayList<String> missing = new ArrayList<>();
                    if (Build.VERSION.SDK_INT >= 33) {
                        if (checkSelfPermission(Manifest.permission.READ_MEDIA_VIDEO) != PackageManager.PERMISSION_GRANTED) {
                            missing.add(Manifest.permission.READ_MEDIA_VIDEO);
                        }
                        if (checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
                            missing.add(Manifest.permission.POST_NOTIFICATIONS);
                        }
                    } else if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
                        if (checkSelfPermission(Manifest.permission.READ_EXTERNAL_STORAGE) != PackageManager.PERMISSION_GRANTED) {
                            missing.add(Manifest.permission.READ_EXTERNAL_STORAGE);
                        }
                    }
                    if (missing.isEmpty()) {
                        result.success(storagePermissionMap());
                        break;
                    }
                    if (pendingPermissionResult != null) {
                        pendingPermissionResult.success(storagePermissionMap());
                    }
                    pendingPermissionResult = result;
                    requestPermissions(missing.toArray(new String[0]), STORAGE_PERMISSION_REQUEST);
                    break;
                }
                case "openAppSettings":
                    try {
                        Intent intent = new Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS);
                        intent.setData(Uri.fromParts("package", getPackageName(), null));
                        startActivity(intent);
                        result.success(true);
                    } catch (Exception e) {
                        result.success(false);
                    }
                    break;
                default:
                    result.notImplemented();
            }
        });
    }
    private HashMap<String, Object> storagePermissionMap() {
        boolean mediaGranted;
        boolean notificationsGranted;
        if (Build.VERSION.SDK_INT >= 33) {
            mediaGranted = checkSelfPermission(Manifest.permission.READ_MEDIA_VIDEO) == PackageManager.PERMISSION_GRANTED;
            notificationsGranted = checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED;
        } else if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
            mediaGranted = checkSelfPermission(Manifest.permission.READ_EXTERNAL_STORAGE) == PackageManager.PERMISSION_GRANTED;
            notificationsGranted = true;
        } else {
            mediaGranted = true;
            notificationsGranted = true;
        }
        HashMap<String, Object> out = new HashMap<>();
        out.put("appStorageReady", true);
        out.put("mediaGranted", mediaGranted);
        out.put("notificationsGranted", notificationsGranted);
        out.put("sdk", Build.VERSION.SDK_INT);
        return out;
    }
    @Override public void onRequestPermissionsResult(int requestCode, @NonNull String[] permissions, @NonNull int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == STORAGE_PERMISSION_REQUEST && pendingPermissionResult != null) {
            MethodChannel.Result callback = pendingPermissionResult;
            pendingPermissionResult = null;
            callback.success(storagePermissionMap());
        }
    }
    private void setBrightness(float value) {
        WindowManager.LayoutParams attributes = getWindow().getAttributes();
        attributes.screenBrightness = value < 0 ? -1 : Math.max(0.02f, Math.min(1f, value));
        getWindow().setAttributes(attributes);
    }
    @Override protected void onResume() {
        super.onResume();
        if (appUpdate != null) appUpdate.resumed();
        if (frameRate != null) frameRate.foreground(true);
    }
    @Override public void onPictureInPictureModeChanged(boolean isInPictureInPictureMode, Configuration newConfig) {
        super.onPictureInPictureModeChanged(isInPictureInPictureMode, newConfig);
        inPip = isInPictureInPictureMode;
        if (channel != null) {
            runOnUiThread(() -> {
                if (channel != null) channel.invokeMethod("pipChanged", isInPictureInPictureMode);
            });
        }
    }
    @Override protected void onPause() {
        UpdateInstallReceiver.pause(this);
        if (frameRate != null) frameRate.foreground(false);
        if (playerStatus != null) playerStatus.reset();
        boolean pipActive = inPip || (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N && isInPictureInPictureMode());
        if (!pipActive) {
            interrupt("已暂停");
        }
        super.onPause();
    }
    @Override public void onActivityResult(int request, int result, Intent data) {
        super.onActivityResult(request, result, data);
        if (request == LogExportBridge.REQUEST && logExport != null) logExport.result(result, data);
        if (request == SubtitleImportBridge.REQUEST && subtitleImport != null) subtitleImport.result(result, data);
        if (request == VideoScreenshotBridge.REQUEST && videoScreenshot != null) videoScreenshot.document(result, data);
    }
    @Override protected void onDestroy() {
        if (mediaControl != null) mediaControl.close();
        if (appUpdate != null) appUpdate.close();
        if (frameRate != null) frameRate.close();
        if (orientationChannel != null) { orientationChannel.setMethodCallHandler(null); orientationChannel = null; }
        if (storageChannel != null) { storageChannel.setMethodCallHandler(null); storageChannel = null; }
        pendingPermissionResult = null;
        if (translation != null) translation.destroy();
        if (playerStatus != null) playerStatus.destroy();
        if (playbackNetwork != null) playbackNetwork.close();
        if (videoScreenshot != null) videoScreenshot.close();
        if (nativeHdr != null) nativeHdr.close();
        if (logExport != null) logExport.destroy();
        if (subtitleImport != null) subtitleImport.destroy();
        if (discBridge != null) discBridge.destroy();
        if (audio != null) { playbackFocus.release(); audio.unregisterAudioDeviceCallback(devices); }
        if (channel != null) { unregisterReceiver(noisy); channel.setMethodCallHandler(null); channel = null; }
        super.onDestroy();
    }
}
