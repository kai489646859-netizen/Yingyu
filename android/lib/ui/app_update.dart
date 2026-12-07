import 'dart:io';
import 'package:flutter/material.dart';
import '../core/app_update.dart';
import '../core/log.dart';
import '../core/yingyu_services.dart';
import 'confirm.dart';
import '../version.dart';

class AndroidBetaUpdateTile extends StatelessWidget {
  const AndroidBetaUpdateTile({
    super.key,
    required this.beta,
    this.onInstallInApp,
    this.busy = false,
  });
  final AndroidBetaRelease beta;
  final VoidCallback? onInstallInApp;
  final bool busy;

  @override
  Widget build(BuildContext context) {
    final installer = beta.installer;
    final sizeLabel = installer == null
        ? null
        : '${(installer.size / (1024 * 1024)).toStringAsFixed(1)} MB';
    return ListTile(
      title: Text(
        sizeLabel == null
            ? 'Android 测试版 ${beta.version}'
            : 'Android 测试版 ${beta.version} · $sizeLabel',
      ),
      subtitle: Column(
        mainAxisSize: MainAxisSize.min,
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          if (beta.announcement.isNotEmpty) Text(beta.announcement),
          const SizedBox(height: 6),
          Wrap(
            spacing: 8,
            runSpacing: 6,
            children: [
              if (installer != null && onInstallInApp != null)
                FilledButton(
                  onPressed: busy ? null : onInstallInApp,
                  child: const Text('软件内更新测试版'),
                ),
              TextButton(
                onPressed: () async {
                  final opened = await AndroidAppUpdate.openBetaRelease(beta);
                  if (!opened && context.mounted) {
                    ScaffoldMessenger.of(context).showSnackBar(
                      const SnackBar(content: Text('无法打开 Beta 发布页')),
                    );
                  }
                },
                child: Text(installer != null ? '查看发布页' : '前往发布页下载 Beta'),
              ),
            ],
          ),
        ],
      ),
    );
  }
}

class AndroidUpdatePanel extends StatefulWidget {
  const AndroidUpdatePanel({super.key, this.log});
  final DiagnosticLog? log;
  @override
  State<AndroidUpdatePanel> createState() => _AndroidUpdatePanelState();
}

class _AndroidUpdatePanelState extends State<AndroidUpdatePanel> {
  final update = AndroidAppUpdate.shared;
  bool githubFirst = false, deferred = false;

  @override
  void initState() {
    super.initState();
    if (Platform.isAndroid) update.restore();
  }

  String size(int bytes) => '${(bytes / (1024 * 1024)).toStringAsFixed(1)} MB';

  String _speedText(double bytesPerSecond) {
    if (bytesPerSecond <= 0) return '';
    if (bytesPerSecond >= 1024 * 1024) {
      return ' · ${(bytesPerSecond / (1024 * 1024)).toStringAsFixed(1)} MB/s';
    }
    return ' · ${(bytesPerSecond / 1024).toStringAsFixed(0)} KB/s';
  }

  @override
  Widget build(BuildContext context) {
    if (!Platform.isAndroid) return const SizedBox.shrink();
    final log = widget.log;
    void recordUpdate(String detail) => log?.add(LogArea.app, '应用更新 · $detail');
    return ListenableBuilder(
      listenable: update,
      builder: (_, _) {
        final asset = update.release;
        final beta = update.betaRelease;
        final notes = asset?.announcement ?? '';
        final busy = update.checking || update.downloading || update.installing;
        return Card(
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              ListTile(
                leading: const Icon(Icons.system_update),
                title: Text(
                  asset == null || deferred
                      ? '软件更新'
                      : asset.prerelease
                      ? '发现新测试版 ${asset.version}'
                      : '发现新版本 v${asset.version}',
                ),
                subtitle: Text(
                  '当前版本 ${appVersion.startsWith('beta.') ? appVersion : 'v$appVersion'}',
                ),
              ),
              if (asset != null && !deferred && notes.isNotEmpty)
                Padding(
                  padding: const EdgeInsets.symmetric(horizontal: 16),
                  child: Text(notes),
                ),
              if (asset != null && !deferred)
                Padding(
                  padding: const EdgeInsets.fromLTRB(18, 4, 16, 0),
                  child: Text('Android ${asset.version} · ${size(asset.size)}'),
                ),
              if (asset != null &&
                  (update.bytes > 0 || update.downloading))
                Padding(
                  padding: const EdgeInsets.fromLTRB(18, 8, 16, 0),
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      LinearProgressIndicator(
                        value: (update.bytes / asset.size).clamp(0, 1),
                      ),
                      const SizedBox(height: 4),
                      Text(
                        '${size(update.bytes)} / ${size(asset.size)}${update.downloading ? _speedText(update.bytesPerSecond) : ''}',
                      ),
                    ],
                  ),
                ),
              if (update.message case final text?)
                Padding(
                  padding: const EdgeInsets.fromLTRB(18, 6, 16, 0),
                  child: Text(text),
                ),
              Padding(
                padding: const EdgeInsets.fromLTRB(18, 8, 16, 6),
                child: Wrap(
                  spacing: 8,
                  runSpacing: 8,
                  children: [
                    OutlinedButton(
                      onPressed: busy
                          ? null
                          : () {
                              setState(() => deferred = false);
                              update.check(
                                diagnostic: recordUpdate,
                                githubFirst: githubFirst,
                                includeBeta: true,
                              );
                            },
                      child: Text(update.checking ? '正在检查…' : '检查更新'),
                    ),
                    if (asset != null && !deferred)
                      FilledButton(
                        onPressed: update.downloading
                            ? update.pause
                            : busy
                            ? null
                            : update.verified
                            ? update.install
                            : () => update.download(diagnostic: recordUpdate),
                        child: Text(
                          update.downloading
                              ? '暂停下载'
                              : update.verified
                              ? '安装更新'
                              : update.bytes > 0
                              ? '继续下载'
                              : '立即更新',
                        ),
                      ),
                    if (asset != null && !busy && !deferred)
                      TextButton(
                        onPressed: () => setState(() => deferred = true),
                        child: const Text('稍后更新'),
                      ),
                    if (asset != null && update.bytes > 0 && !busy)
                      TextButton(
                        onPressed: () async {
                          final ok = await confirmDestructiveAction(
                            context,
                            title: '删除已下载的安装包？',
                            message: '删除后如需安装更新需要重新下载该版本安装包。',
                            confirmLabel: '确认删除',
                          );
                          if (ok && mounted) await update.discard();
                        },
                        child: const Text('删除下载'),
                      ),
                  ],
                ),
              ),
              if (YingyuServices.mirrorAvailable)
                ListTile(
                  title: const Text('优先下载源'),
                  subtitle: Text(
                    update.downloading && update.activeSourceLabel != null
                        ? '当前下载源：${update.activeSourceLabel}（失败自动回退）'
                        : asset == null
                        ? '默认优先 CNB 加速，失败自动回退 GitHub 官方源'
                        : (asset.mirrorEnvelope == null
                              ? '版本信息来自 GitHub 官方源（支持自动容灾）'
                              : '版本信息来自 ${YingyuServices.mirrorDisplayName}（失败自动回退 GitHub）'),
                  ),
                  trailing: DropdownButton<bool>(
                    value: githubFirst,
                    onChanged: busy
                        ? null
                        : (value) {
                            if (value != null) {
                              setState(() => githubFirst = value);
                            }
                          },
                    items: [
                      DropdownMenuItem(
                        value: false,
                        child: Text(YingyuServices.mirrorDisplayName),
                      ),
                      const DropdownMenuItem(
                        value: true,
                        child: Text('GitHub 官方源'),
                      ),
                    ],
                  ),
                )
              else
                const ListTile(dense: true, subtitle: Text('下载源 · GitHub 官方源')),
              if (beta != null && asset?.version != beta.version)
                AndroidBetaUpdateTile(
                  beta: beta,
                  busy: busy,
                  onInstallInApp: beta.installer == null
                      ? null
                      : () {
                          setState(() => deferred = false);
                          update.startBetaUpdate(diagnostic: recordUpdate);
                        },
                ),
            ],
          ),
        );
      },
    );
  }
}
