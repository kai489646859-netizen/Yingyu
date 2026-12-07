import 'dart:convert';
import 'dart:io';
import 'dart:math';
import 'package:archive/archive.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import '../core/app_update.dart';
import '../core/log.dart';
import '../core/log_export.dart';
import '../core/yingyu_services.dart';
import '../ui/surface.dart';
import '../version.dart';

class PlaybackReport {
  PlaybackReport({
    required this.log,
    required DateTime started,
    required this.title,
    required this.position,
    DateTime? created,
    this.general = false,
  }) : time = created ?? DateTime.now() {
    final cutoff = time.subtract(const Duration(minutes: 10));
    final rows = <String>[];
    var bytes = 0;
    for (final row in log.entries.reversed) {
      if (row.time.isBefore(cutoff) ||
          row.time.isBefore(started) ||
          row.time.isAfter(time) ||
          row.version != appVersion ||
          row.buildCode != androidVersionCode ||
          !const {
            LogArea.player,
            LogArea.network,
            LogArea.route,
          }.contains(row.area)) {
        continue;
      }
      final line = log.sanitize(row.line);
      bytes += utf8.encode(line).length + 1;
      if (bytes > 12 * 1024 || rows.length == 150) break;
      rows.add(line);
    }
    diagnostics = List.unmodifiable(rows);
    runtime = List.unmodifiable(
      log.entries.reversed
          .where(
            (row) =>
                row.area == LogArea.app &&
                row.version == appVersion &&
                row.buildCode == androidVersionCode &&
                !row.time.isBefore(cutoff) &&
                !row.time.isAfter(time),
          )
          .take(30)
          .map((row) => log.sanitize(row.line).characters.take(280).toString()),
    );
  }
  final DiagnosticLog log;
  final String title;
  final Duration position;
  final DateTime time;
  final bool general;
  late final List<String> diagnostics;
  late final List<String> runtime;
  static const categories = [
    '播放异常',
    '更新问题',
    '登录问题',
    '字幕问题',
    '音频问题',
    '弹幕问题',
    '界面与操作',
    '功能建议',
    '其他',
  ];

  String render({
    required String category,
    required String description,
    required bool includeTitle,
    required bool includeDiagnostics,
    bool includeRuntime = false,
    bool includeDevice = false,
  }) {
    return [
      '映屿安卓${general ? '' : '播放'}问题反馈 · $appVersion/code$androidVersionCode',
      '记录时间：${time.toIso8601String()}',
      '问题类型：$category',
      if (!general) '播放位置：${position.inMilliseconds / 1000} 秒',
      if (includeTitle) '影片：${log.sanitize(title)}',
      '说明：${log.sanitize(description.trim())}',
      if (includeDiagnostics) ...[
        '${general ? '最近 10 分钟' : '本次播放近 10 分钟'}的脱敏诊断（${diagnostics.length} 条，最新在前）：',
        ...diagnostics,
      ],
      if (includeRuntime) ...['最近的软件运行日志', ...runtime],
      if (includeDevice) ...[
        '系统：${Platform.operatingSystem} ${Platform.operatingSystemVersion}',
        ...diagnostics
            .where((line) => line.contains('hwdec') || line.contains('解码'))
            .take(5),
      ],
    ].join('\n');
  }
}

class PlaybackReportPage extends StatefulWidget {
  const PlaybackReportPage({super.key, required this.report});
  factory PlaybackReportPage.general(DiagnosticLog log) => PlaybackReportPage(
    report: PlaybackReport(
      log: log,
      title: '',
      general: true,
      started: DateTime.now().subtract(const Duration(minutes: 10)),
      position: Duration.zero,
    ),
  );
  final PlaybackReport report;
  @override
  State<PlaybackReportPage> createState() => _PlaybackReportPageState();
}

class _PlaybackReportPageState extends State<PlaybackReportPage> {
  final description = TextEditingController();
  late String category = widget.report.general
      ? PlaybackReport.categories.last
      : PlaybackReport.categories.first;
  String? preview, publicDescription, status;
  bool withTitle = false,
      withDiagnostics = false,
      withRuntime = false,
      withDevice = false,
      picking = false,
      saving = false,
      sending = false,
      sent = false;
  bool get busy => picking || saving || sending;
  Uint8List? screenshot;
  String? receiptId;
  static const _picker = MethodChannel('yingyu/log-export');

  Future<void> _pickScreenshot() async {
    if (busy) return;
    setState(() => picking = true);
    try {
      final data = await _picker.invokeMethod<Uint8List>('openScreenshot');
      if (mounted && data != null) {
        setState(() {
          screenshot = data;
          status = null;
        });
      }
    } catch (_) {
      if (mounted) setState(() => status = '无法读取截图，请重新选择');
    } finally {
      if (mounted) setState(() => picking = false);
    }
  }

  Future<void> _submit() async {
    final text = preview;
    final descriptionToPublish = publicDescription;
    if (text == null || descriptionToPublish == null || busy || sent) return;
    final random = Random.secure();
    final id = receiptId ??= List.generate(
      16,
      (_) => random.nextInt(256).toRadixString(16).padLeft(2, '0'),
    ).join();
    setState(() {
      sending = true;
      status = '正在提交…';
    });
    try {
      await YingyuServices.submitFeedback(
        id,
        text,
        publicDescription: descriptionToPublish,
        screenshot: screenshot,
      );
      if (mounted) {
        setState(() {
          sent = true;
          status = '反馈已收件，描述将发布到 GitHub。反馈编号 $id';
        });
      }
    } on FormatException catch (error) {
      if (mounted) setState(() => status = error.message);
    } catch (_) {
      if (mounted) setState(() => status = '提交未完成，可重试或导出');
    } finally {
      if (mounted) setState(() => sending = false);
    }
  }

  @override
  void dispose() {
    description.dispose();
    super.dispose();
  }

  Future<void> _export({bool copy = false, bool openGitHub = false}) async {
    final text = preview;
    if (text == null || busy) return;
    setState(() => saving = true);
    try {
      if (copy) {
        await Clipboard.setData(ClipboardData(text: text));
        if (openGitHub && !mounted) return;
        final opened = openGitHub && await AndroidAppUpdate.openFeedbackIssue();
        if (mounted) {
          setState(() {
            status = opened
                ? '已复制反馈。请在 GitHub 登录后粘贴到 Issue 正文。'
                : openGitHub
                ? '已复制反馈。浏览器打开失败，可重试或导出文件。'
                : '已复制反馈文字。';
          });
        }
      } else {
        final name = '映屿反馈-${widget.report.time.millisecondsSinceEpoch}';
        final attachment = screenshot;
        final bool exported;
        if (attachment == null) {
          exported = await LogFileExport.saveText(text, '$name.txt');
        } else {
          final archive = Archive()
            ..addFile(ArchiveFile.bytes('反馈.txt', utf8.encode(text)))
            ..addFile(ArchiveFile.bytes('截图.jpg', attachment));
          exported = await LogFileExport.saveBytes(
            ZipEncoder().encodeBytes(archive),
            '$name.zip',
            method: 'saveFeedbackArchive',
          );
        }
        if (mounted) setState(() => status = exported ? '反馈文件已保存' : '已取消导出');
      }
    } catch (_) {
      if (mounted) setState(() => status = '暂时无法${copy ? '复制' : '导出'}反馈');
    } finally {
      if (mounted) setState(() => saving = false);
    }
  }

  @override
  Widget build(BuildContext context) => SurfacePage(
    title: preview != null
        ? '预览反馈'
        : widget.report.general
        ? '问题反馈'
        : '播放问题反馈',
    heightRatio: .88,
    child: Material(
      type: MaterialType.transparency,
      child: ListView(
        key: ValueKey(preview == null),
        shrinkWrap: true,
        padding: const EdgeInsets.all(16),
        children: [
          if (preview == null) ...[
            DropdownButtonFormField<String>(
              initialValue: category,
              decoration: const InputDecoration(labelText: '问题类型'),
              items: [
                for (final option in PlaybackReport.categories)
                  DropdownMenuItem(value: option, child: Text(option)),
              ],
              onChanged: (v) => setState(() => category = v ?? category),
            ),
            TextField(
              controller: description,
              minLines: 2,
              maxLines: 5,
              maxLength: 2000,
              decoration: const InputDecoration(
                labelText: '描述发生了什么',
                hintText: '可补充复现步骤、预期结果或改进建议',
              ),
              onChanged: (_) => setState(() {}),
            ),
            if (!widget.report.general)
              SwitchListTile(
                title: const Text('附上影片名称'),
                value: withTitle,
                onChanged: (v) => setState(() => withTitle = v),
              ),
            SwitchListTile(
              title: const Text('附加播放诊断日志'),
              subtitle: Text(
                '最近 10 分钟内收集到 ${widget.report.diagnostics.length} 条',
              ),
              value: withDiagnostics,
              onChanged: (v) => setState(() => withDiagnostics = v),
            ),
            SwitchListTile(
              title: const Text('附加软件运行日志'),
              value: withRuntime,
              onChanged: (v) => setState(() => withRuntime = v),
            ),
            SwitchListTile(
              title: const Text('附加设备及解码信息'),
              value: withDevice,
              onChanged: (v) => setState(() => withDevice = v),
            ),
            const ListTile(
              leading: Icon(Icons.shield_outlined),
              title: Text('附加资料由你选择，公开前请检查预览中的隐私信息。'),
            ),
            OutlinedButton.icon(
              onPressed: busy ? null : _pickScreenshot,
              icon: const Icon(Icons.add_photo_alternate_outlined),
              label: Text(screenshot == null ? '添加问题截图' : '更换截图'),
            ),
            if (screenshot != null) ...[
              Image.memory(screenshot!, height: 140),
              TextButton(
                onPressed: busy
                    ? null
                    : () => setState(() => screenshot = null),
                child: const Text('移除截图'),
              ),
            ],
            FilledButton(
              onPressed: busy || description.text.trim().runes.length < 3
                  ? null
                  : () => setState(() {
                      status = null;
                      publicDescription = widget.report.log.sanitize(
                        description.text.trim(),
                      );
                      preview = widget.report.render(
                        category: category,
                        description: description.text,
                        includeTitle: withTitle,
                        includeDiagnostics: withDiagnostics,
                        includeRuntime: withRuntime,
                        includeDevice: withDevice,
                      );
                    }),
              child: const Text('预览反馈'),
            ),
          ] else ...[
            if (YingyuServices.origin != null) ...[
              Text(
                '将公开到 GitHub 的问题描述',
                style: Theme.of(context).textTheme.titleMedium,
              ),
              SelectableText(publicDescription!),
              const SizedBox(height: 12),
              Text('私有收件箱预览', style: Theme.of(context).textTheme.titleMedium),
            ],
            SelectableText(preview!),
            const SizedBox(height: 12),
            if (screenshot != null) ...[
              Image.memory(screenshot!, height: 140),
              const Text('导出 ZIP 会包含这张截图。'),
            ],
            const SizedBox(height: 8),
            if (YingyuServices.origin != null) ...[
              const Text('提交后，任何人都能看到公开的问题描述。日志、截图和其他诊断资料仅维护者可见。'),
              FilledButton.icon(
                onPressed: busy || sent || publicDescription!.trim().isEmpty
                    ? null
                    : _submit,
                icon: const Icon(Icons.cloud_upload_outlined),
                label: Text(
                  sent
                      ? '已上传'
                      : sending
                      ? '正在上传…'
                      : '提交并公开描述',
                ),
              ),
            ] else ...[
              const Text('GitHub Issue 和附件公开可见。请检查隐私信息后，在浏览器登录并粘贴反馈或添加导出的附件。'),
              FilledButton.icon(
                onPressed: busy
                    ? null
                    : () => _export(copy: true, openGitHub: true),
                icon: const Icon(Icons.open_in_new),
                label: const Text('复制并前往 GitHub'),
              ),
            ],
            Wrap(
              spacing: 8,
              children: [
                TextButton(
                  onPressed: busy || sent
                      ? null
                      : () => setState(() {
                          preview = publicDescription = status = null;
                          receiptId = null;
                        }),
                  child: const Text('继续编辑'),
                ),
                OutlinedButton(
                  onPressed: busy ? null : () => _export(copy: true),
                  child: const Text('复制文字'),
                ),
                OutlinedButton(
                  onPressed: busy ? null : _export,
                  child: Text(screenshot == null ? '导出 TXT' : '导出 ZIP'),
                ),
              ],
            ),
          ],
          if (status != null) Semantics(liveRegion: true, child: Text(status!)),
        ],
      ),
    ),
  );
}
