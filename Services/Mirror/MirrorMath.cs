namespace iMag.Services.Mirror;

/// <summary>
/// 只有 .NET Core 之后才有的数学函数。
/// 这套代码主程序（.NET 8）与投屏程序（.NET Framework 4.8）共用，后者没有 Math.Clamp。
/// </summary>
internal static class MirrorMath
{
    public static int Clamp(int value, int min, int max)
        => value < min ? min : (value > max ? max : value);
}
