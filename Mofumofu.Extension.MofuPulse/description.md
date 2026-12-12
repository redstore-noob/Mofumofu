# Mofu 面板示例

官方插件示例，演示新版插件 API 的三件事：

1. **沙箱（`IPluginContext.Sandbox`）**
   插件有自己独立的数据目录和密钥保险箱，读不到启动器的全局凭据，也摸不到其它插件。
2. **宿主概览（`IPluginContext.Host`）**
   只给版本号、实例数、账号数这类聚合数字，不含账号名、令牌、文件路径。
3. **响应式小组件（`IPluginContext.Widget.WidgetAddResponsive`）**
   玩家调整小组件尺寸时，宿主会按新的断点重新构建内容，而不是把旧布局拉伸。

权限说明：`widget`（桌面小组件）、`storage`（沙箱配置与密钥）、`readonly`（读取实例信息）、`notify`（提示）。
