import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import '../core/server_line_privacy.dart';

Future<void> serverLineDialog(
  BuildContext context,
  ServerLinePrivacy privacy, {
  String? address,
}) => showDialog<void>(
  context: context,
  builder: (_) => _ServerLineDialog(privacy: privacy, address: address),
);

class _ServerLineDialog extends StatefulWidget {
  const _ServerLineDialog({required this.privacy, this.address});
  final ServerLinePrivacy privacy;
  final String? address;
  @override
  State<_ServerLineDialog> createState() => _ServerLineDialogState();
}

class _ServerLineDialogState extends State<_ServerLineDialog> {
  final pin = TextEditingController(), confirmation = TextEditingController();
  late final bool enabling = !widget.privacy.enabled && widget.address == null;
  String? error;
  bool working = false, revealed = false;
  @override
  void dispose() {
    pin.dispose();
    confirmation.dispose();
    super.dispose();
  }

  Future<void> confirm() async {
    if (working) return;
    setState(() {
      working = true;
      error = null;
    });
    try {
      if (enabling) {
        if (pin.text != confirmation.text) {
          throw const FormatException('两次密码不一致');
        }
        await widget.privacy.enable(pin.text);
      } else {
        final ok = widget.address == null
            ? await widget.privacy.disable(pin.text)
            : await widget.privacy.verify(pin.text);
        if (!ok) throw const FormatException('密码不正确或设置保存失败');
        if (widget.address != null) {
          if (mounted) setState(() => revealed = true);
          return;
        }
      }
      if (mounted) Navigator.pop(context);
    } on FormatException catch (failure) {
      if (mounted) setState(() => error = failure.message);
    } catch (_) {
      if (mounted) setState(() => error = '操作暂未完成');
    } finally {
      if (mounted) setState(() => working = false);
    }
  }

  Widget field(TextEditingController controller, String title) => TextField(
    controller: controller,
    obscureText: true,
    enabled: !working,
    autocorrect: false,
    enableSuggestions: false,
    keyboardType: TextInputType.number,
    maxLength: 6,
    inputFormatters: [FilteringTextInputFormatter.digitsOnly],
    decoration: InputDecoration(labelText: title, counterText: ''),
  );

  @override
  Widget build(BuildContext context) => PopScope(
    canPop: !working,
    child: AlertDialog(
      title: Text(
        widget.address != null
            ? '查看服务器地址'
            : enabling
            ? '开启服务器地址保护'
            : '关闭服务器地址保护',
      ),
      content: revealed
          ? Text(widget.address!)
          : Column(
              mainAxisSize: MainAxisSize.min,
              children: [
                if (enabling) const Text('设置独立的 6 位密码。它用于在映屿中查看地址，请妥善保管。'),
                field(pin, '二级密码'),
                if (enabling) field(confirmation, '再输入一次'),
                if (error != null)
                  Text(
                    error!,
                    style: TextStyle(
                      color: Theme.of(context).colorScheme.error,
                    ),
                  ),
              ],
            ),
      actions: [
        TextButton(
          onPressed: working ? null : () => Navigator.pop(context),
          child: Text(revealed ? '关闭' : '取消'),
        ),
        if (!revealed)
          FilledButton(
            onPressed: working ? null : confirm,
            child: const Text('确认'),
          ),
      ],
    ),
  );
}
