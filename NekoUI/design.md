# NekoUI 设计规范

## 增加的自定义控件

- InfoBar：支持四种颜色（主题色/警告色黄色/错误色红色/提示色蓝色），样式为一条横向填满的栏，最左边显示对应类型的图标，右边显示信息内容

- SideView：将现在主项目中的侧边栏做成可复用控件，同时使用大致与TabControl相同

- Capsule：胶囊，可以输入一段文字+配上一套图标，作为一个一个胶囊，适合简易信息展示

- NekoWindow：将目前自绘的窗口栏样式打包为可复用窗口。

## 部分控件设计规范

> 除了这部分的明确提到的控件外，其他控件可以直接使用Material.Avalonia中的样式与规范设计。Material.Avalonia不作为包引用，而是直接克隆源代码进NekoUI并且加上修改。

- Icon：NekoUI的Icon使用原本在主项目中使用的IconPark

- Font：NekoUI默认内嵌一套与SukiUI相同的Quicksand字体

- Expander：点击后一个非线性动画弹出，在0.5秒内收缩完毕，控件逐渐拉出，动画速度在0.5秒内由快->慢。

- TabControl：类似于shadcn/ui的设计，圆形胶囊+跟随页面变化的指示器

- Card：使用Avalonia近日刚更新的新blur作为背景，默认模糊强度为50%以保证可读性，圆角弧度遵守Material Design设计，不要留有直角等多余内容

- ListBoxItem：在现有的下载页中，把现在鼠标移动到每个项上时增加一个类似于Md3的水波纹，鼠标指针悬于上方的项在鼠标中心出现一个水波纹，由鼠标位置向两侧扩散，整个动画时间约为0.3s，同时解决现在的鼠标指针悬浮时项变宽问题

- TextBox：大体与Material Design中的相同（下划线动画），但背景带一层20%的轻量Blur（直角）

## 动画规范

- 主窗口页面切换与标签页内容切换遵循 MD3 fade through：旧内容 90ms 淡出，新内容 210ms 从 92% 缩放淡入（emphasized decelerate）。
- 旋转/偏转类切页动画仅保留给 NekoSideView（侧栏导航）场景：内容面板带 20° 偏转切入。


