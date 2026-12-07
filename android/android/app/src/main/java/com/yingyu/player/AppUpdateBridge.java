package com.yingyu.player;

import android.app.PendingIntent;
import android.content.ActivityNotFoundException;
import android.content.Intent;
import android.content.pm.PackageInfo;
import android.content.pm.PackageInstaller;
import android.content.pm.PackageManager;
import android.content.pm.Signature;
import android.net.Uri;
import android.os.Build;
import android.provider.Settings;
import java.io.File;
import java.io.FileInputStream;
import java.io.OutputStream;
import java.security.MessageDigest;
import java.util.HashSet;
import java.util.Set;
import java.util.concurrent.Executors;
import java.util.concurrent.ExecutorService;
import io.flutter.embedding.engine.FlutterEngine;
import io.flutter.plugin.common.MethodChannel;

final class AppUpdateBridge {
    private final MainActivity activity;
    private final MethodChannel channel;
    private final ExecutorService executor = Executors.newSingleThreadExecutor();
    private boolean installing, closed;
    private MethodChannel.Result pendingDownloadStart;

    private static boolean isSupportedReleaseVersion(String version) {
        return version != null &&
            version.matches("(?:beta\\.)?[0-9]{1,5}\\.[0-9]{1,5}\\.[0-9]{1,5}(?:\\.(?:0|[1-9][0-9]*))?") &&
            (version.startsWith("beta.")
                ? version.matches("beta\\.[0-9]{1,5}\\.[0-9]{1,5}\\.[0-9]{1,5}\\.(?:0|[1-9][0-9]*)")
                : version.matches("[0-9]{1,5}\\.[0-9]{1,5}\\.[0-9]{1,5}"));
    }

    AppUpdateBridge(MainActivity activity, FlutterEngine engine) {
        this.activity = activity;
        channel = new MethodChannel(engine.getDartExecutor().getBinaryMessenger(), "yingyu/app-update");
        UpdateInstallReceiver.bind(this);
        AppUpdateDownloadService.bind(this);
        File directory = new File(activity.getFilesDir(), "app-updates");
        channel.setMethodCallHandler((call, result) -> {
            switch (call.method) {
                case "directory" -> result.success(directory.getAbsolutePath());
                case "startDownloadService" -> {
                    String version = call.arguments();
                    if (pendingDownloadStart != null || !isSupportedReleaseVersion(version)) {
                        result.error("download", "更新下载请求无效", null);
                        break;
                    }
                    try {
                        pendingDownloadStart = result;
                        activity.startForegroundService(new Intent(activity, AppUpdateDownloadService.class)
                            .putExtra("version", version));
                    } catch (RuntimeException failure) {
                        downloadServiceStopped();
                    }
                }
                case "stopDownloadService" -> {
                    activity.stopService(new Intent(activity, AppUpdateDownloadService.class));
                    if (pendingDownloadStart != null) downloadServiceStopped();
                    result.success(null);
                }
                case "openRepository", "openBetaRelease", "openFeedbackIssue" -> {
                    String address = "https://github.com/kai489646859-netizen/Yingyu";
                    if ("openBetaRelease".equals(call.method)) {
                        String tag = call.arguments();
                        if (tag == null || !tag.matches("(?:android-)?beta\\.[0-9]{1,5}\\.[0-9]{1,5}\\.[0-9]{1,5}\\.(?:0|[1-9][0-9]*)")) {
                            result.error("browser", "Beta 发布地址无效", null);
                            break;
                        }
                        address += "/releases/tag/" + tag;
                    } else if ("openFeedbackIssue".equals(call.method)) {
                        String version = call.arguments();
                        if (version == null || !version.matches("(?:beta\\.)?[0-9]{1,5}\\.[0-9]{1,5}\\.[0-9]{1,5}(?:\\.[0-9]{1,36})?")) {
                            result.error("browser", "反馈页版本无效", null);
                            break;
                        }
                        address = Uri.parse(address + "/issues/new").buildUpon()
                            .appendQueryParameter("title", "[Android] ")
                            .appendQueryParameter("body", "平台：Android\n映屿版本：" + version + "\n\n")
                            .build().toString();
                    }
                    try {
                        Intent browser = new Intent(Intent.ACTION_VIEW, Uri.parse(address));
                        browser.addCategory(Intent.CATEGORY_BROWSABLE);
                        browser.setSelector(new Intent(Intent.ACTION_MAIN)
                            .addCategory(Intent.CATEGORY_APP_BROWSER));
                        activity.startActivity(browser);
                        result.success(null);
                    } catch (ActivityNotFoundException | SecurityException failure) {
                        result.error("browser", "无法打开浏览器", null);
                    }
                }
                case "verifyRelease" -> {
                    boolean verified = false;
                    try {
                        byte[] payload = call.argument("payload");
                        byte[] signature = call.argument("signature");
                        String key = call.argument("key");
                        if (payload != null && payload.length <= 24000 && signature != null &&
                                signature.length <= 512 && key != null && key.length() <= 1024) {
                            byte[] encoded = android.util.Base64.decode(key, android.util.Base64.DEFAULT);
                            var spec = new java.security.spec.X509EncodedKeySpec(encoded);
                            java.security.PublicKey publicKey = null;
                            String algorithm = null;
                            try {
                                publicKey = java.security.KeyFactory.getInstance("EC").generatePublic(spec);
                                algorithm = "SHA256withECDSA";
                            } catch (Exception ignoredEc) {
                                publicKey = java.security.KeyFactory.getInstance("RSA").generatePublic(spec);
                                algorithm = "SHA256withRSA";
                            }
                            var verifier = java.security.Signature.getInstance(algorithm);
                            verifier.initVerify(publicKey);
                            verifier.update(payload);
                            verified = verifier.verify(signature);
                        }
                    } catch (Exception ignored) { }
                    result.success(verified);
                }
                case "permission" -> result.success(activity.getPackageManager().canRequestPackageInstalls());
                case "settings" -> {
                    try {
                        activity.startActivity(new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                            Uri.parse("package:" + activity.getPackageName())));
                        result.success(null);
                    } catch (RuntimeException failure) {
                        result.error("settings", "请在系统设置中允许映屿安装应用", null);
                    }
                }
                case "install" -> {
                    String digest = call.argument("digest");
                    String version = call.argument("version");
                    if (installing || "waiting".equals(UpdateInstallReceiver.state) ||
                            "confirming".equals(UpdateInstallReceiver.state) ||
                            digest == null || !digest.matches("[0-9a-f]{64}") ||
                            !isSupportedReleaseVersion(version)) {
                        result.error("update", "安装任务已开始或更新信息无效", null);
                    } else if (!activity.getPackageManager().canRequestPackageInstalls()) {
                        result.error("permission", "需要系统安装授权", null);
                    } else {
                        installing = true;
                        executor.execute(() -> install(new File(directory, digest + ".apk"), digest, version, result));
                    }
                }
                case "installState" -> result.success(UpdateInstallReceiver.state);
                default -> result.notImplemented();
            }
        });
    }

    @SuppressWarnings("deprecation")
    private static Set<Signature> signers(PackageInfo info) {
        Signature[] all = Build.VERSION.SDK_INT >= 28
            ? (info.signingInfo == null ? null : info.signingInfo.getApkContentsSigners())
            : info.signatures;
        Set<Signature> values = new HashSet<>();
        if (all != null) for (Signature signer : all) values.add(signer);
        return values;
    }

    @SuppressWarnings("deprecation")
    private static long versionCode(PackageInfo info) {
        return Build.VERSION.SDK_INT >= 28 ? info.getLongVersionCode() : info.versionCode;
    }

    private void install(File apk, String digest, String version, MethodChannel.Result result) {
        PackageInstaller installer = activity.getPackageManager().getPackageInstaller();
        int id = -1;
        try {
            PackageManager manager = activity.getPackageManager();
            int flags = Build.VERSION.SDK_INT >= 28 ? PackageManager.GET_SIGNING_CERTIFICATES
                : PackageManager.GET_SIGNATURES;
            PackageInfo current = manager.getPackageInfo(activity.getPackageName(), flags);
            PackageInfo next = manager.getPackageArchiveInfo(apk.getAbsolutePath(), flags);
            if (next == null || !current.packageName.equals(next.packageName) ||
                    !version.equals(next.versionName) || versionCode(next) <= versionCode(current) ||
                    signers(current).isEmpty() || !signers(current).equals(signers(next))) {
                throw new IllegalArgumentException("APK 与当前包名、签名或版本不匹配");
            }
            PackageInstaller.SessionParams params =
                new PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL);
            params.setAppPackageName(current.packageName);
            params.setSize(apk.length());
            if (Build.VERSION.SDK_INT >= 31) params.setRequireUserAction(
                PackageInstaller.SessionParams.USER_ACTION_REQUIRED);
            id = installer.createSession(params);
            try (PackageInstaller.Session session = installer.openSession(id)) {
                MessageDigest sha = MessageDigest.getInstance("SHA-256");
                try (FileInputStream input = new FileInputStream(apk);
                        OutputStream output = session.openWrite("base.apk", 0, apk.length())) {
                    byte[] bytes = new byte[256 * 1024];
                    int count;
                    while ((count = input.read(bytes)) != -1) {
                        sha.update(bytes, 0, count);
                        output.write(bytes, 0, count);
                    }
                    session.fsync(output);
                }
                byte[] expected = new byte[32];
                for (int i = 0; i < 32; i++) {
                    expected[i] = (byte) Integer.parseInt(digest.substring(i * 2, i * 2 + 2), 16);
                }
                if (!MessageDigest.isEqual(sha.digest(), expected)) {
                    throw new IllegalArgumentException("APK 校验失败，请删除后重新下载");
                }
                Intent callback = new Intent(activity, UpdateInstallReceiver.class)
                    .setAction(activity.getPackageName() + ".INSTALL_RESULT");
                PendingIntent pending = PendingIntent.getBroadcast(activity, id, callback,
                    PendingIntent.FLAG_UPDATE_CURRENT | (Build.VERSION.SDK_INT >= 31 ? PendingIntent.FLAG_MUTABLE : 0));
                UpdateInstallReceiver.committing(id);
                session.commit(pending.getIntentSender());
            }
            activity.runOnUiThread(() -> {
                installing = false;
                if (!closed) result.success(null);
            });
        } catch (Exception failure) {
            if (id >= 0) {
                try { installer.abandonSession(id); } catch (RuntimeException ignored) {}
            }
            final String message = failure instanceof IllegalArgumentException
                ? failure.getMessage() : "无法启动系统安装，请检查存储空间和安装权限";
            final int failedSession = id;
            activity.runOnUiThread(() -> {
                installing = false;
                UpdateInstallReceiver.failed(failedSession);
                if (!closed) result.error("install", message, null);
            });
        }
    }

    void resumed() { UpdateInstallReceiver.resume(activity); }

    void installationChanged(String state) {
        if (!closed) channel.invokeMethod("changed", state);
    }

    void downloadServiceReady() {
        MethodChannel.Result result = pendingDownloadStart;
        pendingDownloadStart = null;
        if (result != null) result.success(null);
    }

    void downloadServiceStopped() {
        MethodChannel.Result result = pendingDownloadStart;
        pendingDownloadStart = null;
        if (result != null) {
            result.error("download", "系统无法启动后台下载，请返回映屿后重试", null);
        } else if (!closed) {
            channel.invokeMethod("downloadServiceStopped", null);
        }
    }

    void close() {
        closed = true;
        UpdateInstallReceiver.unbind(this);
        AppUpdateDownloadService.unbind(this);
        activity.stopService(new Intent(activity, AppUpdateDownloadService.class));
        if (pendingDownloadStart != null) downloadServiceStopped();
        channel.setMethodCallHandler(null);
        executor.shutdown();
    }
}
