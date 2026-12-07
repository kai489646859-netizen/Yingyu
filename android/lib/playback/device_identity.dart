/// System declarations only. A model code is not a verified retail name.
class DeviceIdentity {
  const DeviceIdentity({
    this.manufacturer = '',
    this.brand = '',
    this.model = '',
    this.androidRelease = '',
    this.sdk = 0,
    this.soc = '',
    this.hardware = '',
    this.abi = '',
    this.totalRamMiB = 0,
    this.lowMemory = false,
    this.screenWidth = 0,
    this.screenHeight = 0,
    this.density = 0,
    this.refreshHz = 0,
    this.maxRefreshHz = 0,
    this.hdrTypes = const [],
  });

  final String manufacturer, brand, model, androidRelease;
  final int sdk;
  final String soc, hardware, abi;
  final int totalRamMiB;
  final bool lowMemory;
  final int screenWidth, screenHeight;
  final double density, refreshHz, maxRefreshHz;
  final List<int> hdrTypes;

  factory DeviceIdentity.parse(Object? raw) {
    if (raw is! Map) return const DeviceIdentity();
    String field(String key) {
      final value = raw[key];
      if (value is! String) return '';
      final text = value.trim();
      if (text.isEmpty ||
          text.length > 80 ||
          const {'unknown', 'null', 'n/a'}.contains(text.toLowerCase()) ||
          RegExp(r'[\x00-\x1f\x7f;；\[\]]').hasMatch(text)) {
        return '';
      }
      return text;
    }

    int positiveInt(String key, int max) {
      final value = raw[key];
      return value is int && value > 0 && value <= max ? value : 0;
    }

    double positiveDouble(String key, double max) {
      final value = raw[key];
      if (value is num && value.isFinite && value > 0 && value <= max) {
        return value.toDouble();
      }
      return 0;
    }

    final hdrRaw = raw['hdrTypes'];
    final hdr = <int>[];
    if (hdrRaw is List) {
      for (final item in hdrRaw) {
        if (item is int && item >= 1 && item <= 16 && !hdr.contains(item)) {
          hdr.add(item);
        }
      }
      hdr.sort();
    }

    return DeviceIdentity(
      manufacturer: field('manufacturer'),
      brand: field('brand'),
      model: field('model'),
      androidRelease: field('androidRelease'),
      sdk: positiveInt('sdk', 999),
      soc: field('soc'),
      hardware: field('hardware'),
      abi: field('abi'),
      totalRamMiB: positiveInt('totalRamMiB', 1024 * 1024),
      lowMemory: raw['lowMemory'] == true,
      screenWidth: positiveInt('screenWidth', 16384),
      screenHeight: positiveInt('screenHeight', 16384),
      density: positiveDouble('density', 16),
      refreshHz: positiveDouble('refreshHz', 480),
      maxRefreshHz: positiveDouble('maxRefreshHz', 480),
      hdrTypes: List.unmodifiable(hdr),
    );
  }

  static String shown(String value) => value.isEmpty ? '未提供' : value;

  String get system => [
    if (androidRelease.isNotEmpty) 'Android $androidRelease',
    if (sdk > 0) 'API $sdk',
  ].join(' · ');

  String get chipSummary {
    final parts = [
      if (soc.isNotEmpty) soc,
      if (hardware.isNotEmpty && hardware != soc) hardware,
      if (abi.isNotEmpty) abi,
    ];
    return parts.join('/');
  }

  String get displaySummary {
    if (screenWidth <= 0 || screenHeight <= 0) return '';
    final hz = refreshHz > 0
        ? (maxRefreshHz > refreshHz + 0.5
              ? '${refreshHz.round()}/${maxRefreshHz.round()}Hz'
              : '${refreshHz.round()}Hz')
        : '';
    final dpr = density > 0 ? '@${density.toStringAsFixed(2)}x' : '';
    final hdr = hdrTypes.isNotEmpty ? ' HDR=${hdrTypes.join(",")}' : '';
    return '${screenWidth}x$screenHeight$dpr${hz.isEmpty ? '' : ' $hz'}$hdr';
  }

  String get diagnostic {
    final extras = <String>[
      if (chipSummary.isNotEmpty) '芯片=$chipSummary',
      if (totalRamMiB > 0)
        '内存=${(totalRamMiB / 1024).toStringAsFixed(1)}GiB${lowMemory ? "(低内存)" : ""}',
      if (displaySummary.isNotEmpty) '屏幕=$displaySummary',
    ];
    return '设备信息（系统报告）：'
        '制造商=${shown(manufacturer)}；品牌=${shown(brand)}；'
        '型号=${shown(model)}；系统=${shown(system)}'
        '${extras.isEmpty ? '' : '；${extras.join('；')}'}；未推断营销名称';
  }
}
