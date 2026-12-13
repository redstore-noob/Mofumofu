namespace Mofumofu.Launcher.Views;

/// <summary>
/// 仅供能安全暂停的内置页使用。页面自身在真实 Attach / Detach 时调用同一对方法；
/// 导航宿主在转场结束后隐藏、再次显示时调用。隐藏之后可能直接被淘汰，故必须幂等。
/// 依赖子控件 Detach 清理的页面应继续使用物理摘挂，不实现此接口。
/// </summary>
internal interface IRetainedPage
{
    void ActivatePage();
    void DeactivatePage();
}
