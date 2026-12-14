namespace iMag.Services;

/// <summary>
/// 由多任务页承载的工具页。
///
/// 工具页的「返回」有两种含义：独立打开时回上一页 / 回工具箱；被多任务页承载时
/// 必须解释成「关闭这个工具实例」。区分依据就是本接口的标记 —— 由
/// <see cref="MultiTaskManager.EnsureLoaded"/> 在工具页挂进多任务宿主时置位。
///
/// 用接口而不是逐个 is 判断：新增工具页只要实现它，就不会漏掉标记，
/// 否则返回按钮会在工具自己的 Frame 里再压一层工具箱页，标题与内容对不上。
/// </summary>
public interface IMultiTaskHosted
{
    bool IsMultiTaskHosted { get; set; }
}
