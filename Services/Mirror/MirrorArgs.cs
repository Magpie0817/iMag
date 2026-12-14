namespace iMag.Services.Mirror;

/// <summary>
/// 实时屏幕的导航参数。
/// 只传 udid（工具箱与设备详情页的老入口）时走截图服务；
/// 传本类型时走越狱插件提供的 VNC 服务，<see cref="Wifi"/> 为空表示走 USB。
/// </summary>
public sealed record MirrorArgs(string Udid, int Port, string Password, string Wifi);
