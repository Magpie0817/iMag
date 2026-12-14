using System.Collections.Generic;
using System.Threading.Tasks;

namespace iMag.Helpers;

/// <summary>
/// 「当前这一页要自己吃掉拖进来的 IPA」。
///
/// 背景：主窗口根布局挂着全局拖放，任何 .ipa 拖到任意位置都会被送去「应用管理」
/// 安装 —— 但对「IPA 签名」页来说，用户拖 IPA 进来是要**加进待签名列表**，
/// 一旦被全局处理抢走，页面会直接跳去安装页，看起来像点错了按钮。
///
/// 所以导航内容页只要实现这个接口，窗口在处理拖放前会先问它一句：
///   · XAML 拖放（普通权限）→ MainWindow.HandleIpaDropAsync 先走接口；
///   · WM_DROPFILES 桥接（管理员权限）→ WindowDragDropBridge.SetPageHandler。
/// 两边都走同一条判定，行为一致。
/// </summary>
public interface IIpaDropTarget
{
    /// <summary>拖到本页时显示在光标旁的提示文案（例如「添加到签名列表」）。</summary>
    string DropCaption { get; }

    /// <summary>接收一批文件路径（可能混有非 .ipa，由页面自己过滤）。</summary>
    Task AcceptIpaDropAsync(IReadOnlyList<string> paths);
}
