import 'dart:convert';
import 'dart:math';
import 'package:crypto/crypto.dart';
import 'package:flutter/foundation.dart';
import 'package:shared_preferences/shared_preferences.dart';

class ServerLinePrivacy extends ChangeNotifier {
  ServerLinePrivacy(this.prefs);
  static const storageKey = 'yingyu.serverLineProtection.v1';
  static ServerLinePrivacy? current;
  static String visible(String address) =>
      current?.enabled == true ? '服务器地址已隐藏' : address;

  final SharedPreferences prefs;
  bool get enabled => prefs.getString(storageKey) != null;

  Future<void> enable(String pin) async {
    if (enabled || !RegExp(r'^\d{6}$').hasMatch(pin)) {
      throw const FormatException('请设置 6 位数字密码');
    }
    final random = Random.secure();
    final salt = List.generate(16, (_) => random.nextInt(256));
    final digest = await compute(_derive, (pin, salt));
    if (!await prefs.setString(storageKey, '${base64Encode(salt)}.$digest')) {
      throw const FormatException('未能保存线路隐私设置');
    }
    notifyListeners();
  }

  Future<bool> verify(String pin) async {
    final value = prefs.getString(storageKey);
    if (value == null || !RegExp(r'^\d{6}$').hasMatch(pin)) return false;
    try {
      final fields = value.split('.');
      if (fields.length != 2 || fields[1].length != 64) return false;
      final actual = await compute(_derive, (pin, base64Decode(fields[0])));
      var mismatch = 0;
      for (var i = 0; i < actual.length; i++) {
        mismatch |= actual.codeUnitAt(i) ^ fields[1].codeUnitAt(i);
      }
      return mismatch == 0 && value == prefs.getString(storageKey);
    } on FormatException {
      return false;
    }
  }

  Future<bool> disable(String pin) async {
    if (!await verify(pin)) return false;
    if (!await prefs.remove(storageKey)) return false;
    notifyListeners();
    return true;
  }
}

String _derive((String, List<int>) input) {
  final hmac = Hmac(sha256, ascii.encode(input.$1));
  var prf = hmac.convert([...input.$2, 0, 0, 0, 1]).bytes;
  final result = List<int>.of(prf);
  for (var round = 1; round < 120000; round++) {
    prf = hmac.convert(prf).bytes;
    for (var i = 0; i < result.length; i++) {
      result[i] ^= prf[i];
    }
  }
  return Digest(result).toString();
}
