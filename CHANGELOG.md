# 1.3.3

改善与 Adaptive Networks Remain（ANR）的兼容性（Issue #5）。修复 Release 版缺少调试类型时的重复兼容检查，以及扩容存档中原版容量的 ANR 数据可能导致的读档反序列化错误。

Improved compatibility with Adaptive Networks Remain (ANR) (Issue #5). Fixed repeated compatibility checks when debug-only types are absent in release builds, and deserialization errors when expanded city saves contain vanilla-capacity ANR data.

# 1.3.2

修复搬迁建筑时服务覆盖计算可能发生的数组越界（Issue #4）、加载扩容存档时的水电队列容量问题，以及道路维护车、扫雪车和水车对高编号路段的校验问题。修复首次打开设置时「导出诊断包」按钮可能无响应的问题。

Fixed a possible out-of-bounds error in service coverage calculations when relocating buildings (Issue #4), utility queue capacity when loading expanded saves, and high-ID road segment validation for road maintenance trucks, snowplows, and water trucks. Also fixed the Export Diagnostic Bundle button sometimes being unresponsive when Settings first opens.

# 1.3.1

适配游戏版本 1.21.2-f5。
