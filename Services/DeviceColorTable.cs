using System;

namespace iMag.Services;

/// <summary>
/// i4Tools 缓存中的设备颜色对照表（FrontColor / BackColor → 颜色名）。
///
/// 该表按产品类型区分同一原始值在不同机型上的含义，覆盖旧系统直接返回的
/// 英文名 / 十六进制值和新系统的数字档位；DeviceColorRules 在读取颜色时优先查表，
/// 表里没有的取值再回退到 DeviceColorMap。
///
/// 数据源：i4Tools devices_table.txt（版本 2026.11.23.01）的 Images 区段。
/// </summary>
internal static class DeviceColorTable
{
    private sealed record Row(string FrontRaw, string FrontLabel, string BackRaw, string BackLabel);
    private sealed record Block(string[] ProductTypes, Row[] Rows);

    private static readonly Block[] Blocks =
    {
        new Block(
            new[] { "iPod4,1" },
            new Row[]
            {
                new Row("black", "黑色", "black", "银色"),
                new Row("white", "白色", "black", "银色"),
            }),
        new Block(
            new[] { "iPod5,1" },
            new Row[]
            {
                new Row("black", "黑色", "black", "黑色"),
                new Row("black", "黑色", "silver", "银色"),
                new Row("white", "白色", "silver", "银色"),
                new Row("white", "白色", "sparrow", "深空灰"),
                new Row("white", "白色", "blue", "蓝色"),
                new Row("white", "白色", "pink", "粉色"),
                new Row("white", "白色", "red", "红色"),
                new Row("white", "白色", "yellow", "黄色"),
            }),
        new Block(
            new[] { "iPod7,1" },
            new Row[]
            {
                new Row("#3b3b3c", "黑色", "#6b6a6d", "深空灰"),
                new Row("#e1e4e3", "白色", "#dadcdb", "银色"),
                new Row("#e1e4e3", "白色", "#e1ccb7", "金色"),
                new Row("#e1e4e3", "白色", "#c6353f", "红色"),
                new Row("#e1e4e3", "白色", "#458dce", "蓝色"),
                new Row("#e1e4e3", "白色", "#e75090", "粉色"),
            }),
        new Block(
            new[] { "iPod9,1" },
            new Row[]
            {
                new Row("2", "白色", "2", "银色"),
                new Row("2", "白色", "3", "金色"),
                new Row("2", "白色", "4", "粉色"),
                new Row("2", "黑色", "5", "深空灰"),
                new Row("2", "白色", "6", "红色"),
                new Row("2", "白色", "9", "蓝色"),
            }),
        new Block(
            new[] { "iPad1,1" },
            new Row[]
            {
                new Row("black", "黑色", "silver", "银色"),
            }),
        new Block(
            new[] { "iPad2,1", "iPad2,2", "iPad2,3", "iPad2,4" },
            new Row[]
            {
                new Row("black", "黑色", "silver", "银色"),
                new Row("white", "白色", "silver", "银色"),
            }),
        new Block(
            new[] { "iPad2,5", "iPad2,6", "iPad2,7" },
            new Row[]
            {
                new Row("black", "黑色", "slate", "黑色"),
                new Row("white", "白色", "silver", "银色"),
            }),
        new Block(
            new[] { "iPad3,1", "iPad3,2", "iPad3,3", "iPad3,4", "iPad3,5", "iPad3,6" },
            new Row[]
            {
                new Row("black", "黑色", "silver", "银色"),
                new Row("white", "白色", "silver", "银色"),
            }),
        new Block(
            new[] { "iPad4,1", "iPad4,2", "iPad4,3" },
            new Row[]
            {
                new Row("#e1e4e3", "白色", "#d7d9d8", "银色"),
                new Row("#3b3b3c", "黑色", "#99989b", "深空灰"),
            }),
        new Block(
            new[] { "iPad4,4", "iPad4,5", "iPad4,6" },
            new Row[]
            {
                new Row("#e1e4e3", "白色", "#d7d9d8", "银色"),
                new Row("#3b3b3c", "黑色", "#99989b", "深空灰"),
            }),
        new Block(
            new[] { "iPad4,7", "iPad4,8", "iPad4,9", "iPad5,1", "iPad5,2" },
            new Row[]
            {
                new Row("#e1e4e3", "白色", "#e1ccb5", "金色"),
                new Row("#e1e4e3", "白色", "#d7d9d8", "银色"),
                new Row("#3b3b3c", "黑色", "#b4b5b9", "深空灰"),
            }),
        new Block(
            new[] { "iPad5,3", "iPad5,4" },
            new Row[]
            {
                new Row("#e1e4e3", "白色", "#e1ccb5", "金色"),
                new Row("#e1e4e3", "白色", "#d7d9d8", "银色"),
                new Row("#3b3b3c", "黑色", "#b4b5b9", "深空灰"),
            }),
        new Block(
            new[] { "iPad6,11", "iPad6,12" },
            new Row[]
            {
                new Row("2", "白色", "3", "金色"),
                new Row("2", "白色", "2", "银色"),
                new Row("1", "黑色", "1", "深空灰"),
            }),
        new Block(
            new[] { "iPad6,3", "iPad6,4" },
            new Row[]
            {
                new Row("#e4e7e8", "白色", "#e4c1b9", "玫瑰金"),
                new Row("#272728", "黑色", "#b9b7ba", "深空灰"),
                new Row("#e4e7e8", "白色", "#e1ccb7", "金色"),
                new Row("#e4e7e8", "白色", "#dadcdb", "银色"),
            }),
        new Block(
            new[] { "iPad6,7", "iPad6,8" },
            new Row[]
            {
                new Row("#3b3b3c", "黑色", "#b4b5b9", "深空灰"),
                new Row("#e1e4e3", "白色", "#e1ccb5", "金色"),
                new Row("#e1e4e3", "白色", "#d7d9d8", "银色"),
            }),
        new Block(
            new[] { "iPad7,1", "iPad7,2" },
            new Row[]
            {
                new Row("#3b3b3c", "黑色", "#b4b5b9", "深空灰"),
                new Row("#e1e4e3", "白色", "#e1ccb5", "金色"),
                new Row("#e1e4e3", "白色", "#d7d9d8", "银色"),
                new Row("1", "黑色", "1", "深空灰"),
                new Row("2", "白色", "3", "金色"),
                new Row("2", "白色", "2", "银色"),
            }),
        new Block(
            new[] { "iPad7,3", "iPad7,4" },
            new Row[]
            {
                new Row("2", "白色", "4", "玫瑰金"),
                new Row("1", "黑色", "1", "深空灰"),
                new Row("2", "白色", "3", "金色"),
                new Row("2", "白色", "2", "银色"),
            }),
        new Block(
            new[] { "iPad7,5", "iPad7,6", "iPad7,11", "iPad7,12", "iPad11,6", "iPad11,7", "iPad12,1", "iPad12,2" },
            new Row[]
            {
                new Row("1", "黑色", "1", "深空灰"),
                new Row("2", "白色", "3", "金色"),
                new Row("2", "白色", "2", "银色"),
            }),
        new Block(
            new[] { "iPad8,1", "iPad8,2", "iPad8,3", "iPad8,4", "iPad8,9", "iPad8,10", "iPad13,4", "iPad13,5", "iPad13,6", "iPad13,7", "iPad14,3", "iPad14,4" },
            new Row[]
            {
                new Row("1", "黑色", "1", "深空灰"),
                new Row("1", "黑色", "2", "银色"),
            }),
        new Block(
            new[] { "iPad8,5", "iPad8,6", "iPad8,7", "iPad8,8", "iPad8,11", "iPad8,12", "iPad13,8", "iPad13,9", "iPad13,10", "iPad13,11", "iPad14,5", "iPad14,6" },
            new Row[]
            {
                new Row("1", "黑色", "1", "深空灰"),
                new Row("1", "黑色", "2", "银色"),
            }),
        new Block(
            new[] { "iPad13,16", "iPad13,17" },
            new Row[]
            {
                new Row("1", "黑色", "1", "深空黑色"),
                new Row("1", "黑色", "4", "蓝色"),
                new Row("1", "黑色", "6", "星光色"),
                new Row("1", "黑色", "7", "紫色"),
                new Row("1", "黑色", "3", "粉色"),
            }),
        new Block(
            new[] { "iPad14,8", "iPad14,9", "iPad15,3", "iPad15,4", "iPad16,8", "iPad16,9" },
            new Row[]
            {
                new Row("1", "黑色", "1", "深空灰"),
                new Row("1", "黑色", "4", "蓝色"),
                new Row("1", "黑色", "6", "星光色"),
                new Row("1", "黑色", "7", "紫色"),
            }),
        new Block(
            new[] { "iPad14,10", "iPad14,11", "iPad15,5", "iPad15,6", "iPad16,10", "iPad16,11" },
            new Row[]
            {
                new Row("1", "黑色", "1", "深空灰"),
                new Row("1", "黑色", "4", "蓝色"),
                new Row("1", "黑色", "6", "星光色"),
                new Row("1", "黑色", "7", "紫色"),
            }),
        new Block(
            new[] { "iPad13,18", "iPad13,19" },
            new Row[]
            {
                new Row("1", "黑色", "3", "黄色"),
                new Row("1", "黑色", "4", "粉色"),
                new Row("1", "黑色", "1", "银色"),
                new Row("1", "黑色", "2", "蓝色"),
            }),
        new Block(
            new[] { "iPad15,7", "iPad15,8" },
            new Row[]
            {
                new Row("1", "黑色", "8", "黄色"),
                new Row("1", "黑色", "3", "粉色"),
                new Row("1", "黑色", "2", "银色"),
                new Row("1", "黑色", "4", "蓝色"),
            }),
        new Block(
            new[] { "iPad11,1", "iPad11,2" },
            new Row[]
            {
                new Row("2", "白色", "3", "金色"),
                new Row("2", "白色", "2", "银色"),
                new Row("1", "黑色", "1", "深空灰"),
            }),
        new Block(
            new[] { "iPad11,3", "iPad11,4" },
            new Row[]
            {
                new Row("2", "白色", "3", "金色"),
                new Row("2", "白色", "2", "银色"),
                new Row("1", "黑色", "1", "深空灰"),
            }),
        new Block(
            new[] { "iPad13,1", "iPad13,2" },
            new Row[]
            {
                new Row("1", "黑色", "1", "深空灰"),
                new Row("1", "黑色", "2", "银色"),
                new Row("1", "黑色", "18", "绿色"),
                new Row("1", "黑色", "3", "玫瑰金"),
                new Row("1", "黑色", "4", "天蓝色"),
            }),
        new Block(
            new[] { "iPad14,1", "iPad14,2", "iPad16,1", "iPad16,2" },
            new Row[]
            {
                new Row("1", "黑色", "3", "粉色"),
                new Row("1", "黑色", "1", "深空灰"),
                new Row("1", "黑色", "6", "星光色"),
                new Row("1", "黑色", "7", "紫色"),
                new Row("1", "黑色", "4", "蓝色"),
            }),
        new Block(
            new[] { "iPad16,3", "iPad16,4", "iPad17,1", "iPad17,2" },
            new Row[]
            {
                new Row("1", "黑色", "1", "深空黑色"),
                new Row("1", "黑色", "2", "银色"),
            }),
        new Block(
            new[] { "iPad16,5", "iPad16,6", "iPad17,3", "iPad17,4" },
            new Row[]
            {
                new Row("1", "黑色", "1", "深空黑色"),
                new Row("1", "黑色", "2", "银色"),
            }),
        new Block(
            new[] { "iPad19,1", "iPad19,2" },
            new Row[]
            {
                new Row("1", "黑色", "1", "午夜色"),
                new Row("1", "黑色", "6", "星光色"),
            }),
        new Block(
            new[] { "iPhone1,2", "iPhone2,1" },
            new Row[]
            {
                new Row("black", "黑色", "black", "黑色"),
                new Row("white", "白色", "white", "白色"),
            }),
        new Block(
            new[] { "iPhone3,1", "iPhone3,2", "iPhone3,3", "iPhone4,1" },
            new Row[]
            {
                new Row("black", "黑色", "black", "黑色"),
                new Row("white", "白色", "white", "白色"),
            }),
        new Block(
            new[] { "iPhone5,1", "iPhone5,2" },
            new Row[]
            {
                new Row("black", "黑色", "slate", "黑色"),
                new Row("white", "白色", "silver", "银色"),
                new Row("#e1e4e3", "白色", "#d7d9d8", "银色"),
                new Row("#3b3b3c", "黑色", "#99989b", "黑色"),
            }),
        new Block(
            new[] { "iPhone5,3", "iPhone5,4" },
            new Row[]
            {
                new Row("#3b3b3c", "黑色", "#faf189", "黄色"),
                new Row("#3b3b3c", "黑色", "#f5f4f7", "白色"),
                new Row("#3b3b3c", "黑色", "#fe767a", "粉色"),
                new Row("#3b3b3c", "黑色", "#a1e877", "绿色"),
                new Row("#3b3b3c", "黑色", "#46abe0", "蓝色"),
            }),
        new Block(
            new[] { "iPhone6,1", "iPhone6,2" },
            new Row[]
            {
                new Row("#e1e4e3", "白色", "#d4c5b3", "金色"),
                new Row("#3b3b3c", "黑色", "#99989b", "深空灰"),
                new Row("#e1e4e3", "白色", "#d7d9d8", "银色"),
            }),
        new Block(
            new[] { "iPhone7,1", "iPhone7,2" },
            new Row[]
            {
                new Row("#e1e4e3", "白色", "#e1ccb5", "金色"),
                new Row("#3b3b3c", "黑色", "#b4b5b9", "深空灰"),
                new Row("#e1e4e3", "白色", "#d7d9d8", "银色"),
            }),
        new Block(
            new[] { "iPhone8,1", "iPhone8,2" },
            new Row[]
            {
                new Row("#e4e7e8", "白色", "#e1ccb7", "金色"),
                new Row("#e4e7e8", "白色", "#e1ccb5", "金色"),
                new Row("#e4e7e8", "白色", "#e4c1b9", "玫瑰金"),
                new Row("2", "白色", "4", "玫瑰金"),
                new Row("#272728", "黑色", "#b9b7ba", "深空灰"),
                new Row("1", "黑色", "1", "深空灰"),
                new Row("#e1e4e3", "白色", "#dadcdb", "银色"),
            }),
        new Block(
            new[] { "iPhone8,4" },
            new Row[]
            {
                new Row("#c8caca", "白色", "#e5bdb5", "玫瑰金"),
                new Row("#c8caca", "白色", "#d6c8b9", "金色"),
                new Row("#121211", "黑色", "#aeb1b8", "深空灰"),
                new Row("#c8caca", "白色", "#dcdede", "银色"),
            }),
        new Block(
            new[] { "iPhone9,1", "iPhone9,2", "iPhone9,3", "iPhone9,4" },
            new Row[]
            {
                new Row("1", "黑色", "1", "黑色"),
                new Row("2", "白色", "4", "玫瑰金"),
                new Row("2", "白色", "3", "金色"),
                new Row("1", "黑色", "5", "亮黑色"),
                new Row("2", "白色", "2", "银色"),
                new Row("2", "白色", "6", "红色"),
            }),
        new Block(
            new[] { "iPhone10,1", "iPhone10,2", "iPhone10,4", "iPhone10,5" },
            new Row[]
            {
                new Row("1", "黑色", "8", "深空灰"),
                new Row("1", "黑色", "1", "深空灰"),
                new Row("2", "白色", "7", "金色"),
                new Row("2", "白色", "3", "金色"),
                new Row("2", "白色", "2", "银色"),
                new Row("1", "黑色", "6", "红色"),
            }),
        new Block(
            new[] { "iPhone10,3", "iPhone10,6" },
            new Row[]
            {
                new Row("1", "黑色", "1", "深空灰"),
                new Row("1", "黑色", "2", "银色"),
            }),
        new Block(
            new[] { "iPhone11,2", "iPhone11,4", "iPhone11,6" },
            new Row[]
            {
                new Row("1", "黑色", "1", "深空灰"),
                new Row("1", "黑色", "2", "银色"),
                new Row("1", "黑色", "4", "金色"),
            }),
        new Block(
            new[] { "iPhone11,8" },
            new Row[]
            {
                new Row("1", "黑色", "1", "黑色"),
                new Row("1", "黑色", "2", "白色"),
                new Row("1", "黑色", "7", "黄色"),
                new Row("1", "黑色", "8", "珊瑚色"),
                new Row("1", "黑色", "9", "蓝色"),
                new Row("1", "黑色", "6", "红色"),
            }),
        new Block(
            new[] { "iPhone12,1" },
            new Row[]
            {
                new Row("1", "黑色", "1", "黑色"),
                new Row("1", "黑色", "2", "白色"),
                new Row("1", "黑色", "6", "红色"),
                new Row("1", "黑色", "7", "黄色"),
                new Row("1", "黑色", "17", "紫色"),
                new Row("1", "黑色", "18", "绿色"),
            }),
        new Block(
            new[] { "iPhone12,3", "iPhone12,5" },
            new Row[]
            {
                new Row("1", "黑色", "1", "深空灰"),
                new Row("1", "黑色", "2", "银色"),
                new Row("1", "黑色", "4", "金色"),
                new Row("1", "黑色", "18", "午夜绿"),
            }),
        new Block(
            new[] { "iPhone12,8" },
            new Row[]
            {
                new Row("1", "黑色", "1", "黑色"),
                new Row("1", "黑色", "2", "白色"),
                new Row("1", "黑色", "6", "红色"),
            }),
        new Block(
            new[] { "iPhone14,6" },
            new Row[]
            {
                new Row("1", "黑色", "1", "午夜色"),
                new Row("1", "黑色", "2", "星光色"),
                new Row("1", "黑色", "6", "红色"),
            }),
        new Block(
            new[] { "iPhone13,3", "iPhone13,4" },
            new Row[]
            {
                new Row("1", "黑色", "2", "银色"),
                new Row("1", "黑色", "3", "金色"),
                new Row("1", "黑色", "9", "深蓝色"),
                new Row("1", "黑色", "1", "石墨色"),
            }),
        new Block(
            new[] { "iPhone13,1", "iPhone13,2" },
            new Row[]
            {
                new Row("1", "黑色", "2", "白色"),
                new Row("1", "黑色", "1", "黑色"),
                new Row("1", "黑色", "9", "蓝色"),
                new Row("1", "黑色", "18", "绿色"),
                new Row("1", "黑色", "17", "紫色"),
                new Row("1", "黑色", "6", "红色"),
            }),
        new Block(
            new[] { "iPhone14,2", "iPhone14,3" },
            new Row[]
            {
                new Row("1", "黑色", "2", "银色"),
                new Row("1", "黑色", "3", "金色"),
                new Row("1", "黑色", "9", "远峰蓝"),
                new Row("1", "黑色", "1", "石墨色"),
                new Row("1", "黑色", "18", "苍岭绿"),
            }),
        new Block(
            new[] { "iPhone14,4", "iPhone14,5" },
            new Row[]
            {
                new Row("1", "黑色", "2", "星光色"),
                new Row("1", "黑色", "1", "午夜色"),
                new Row("1", "黑色", "9", "蓝色"),
                new Row("1", "黑色", "4", "粉色"),
                new Row("1", "黑色", "6", "红色"),
                new Row("1", "黑色", "18", "绿色"),
            }),
        new Block(
            new[] { "iPhone14,7", "iPhone14,8" },
            new Row[]
            {
                new Row("1", "黑色", "2", "星光色"),
                new Row("1", "黑色", "1", "午夜色"),
                new Row("1", "黑色", "9", "蓝色"),
                new Row("1", "黑色", "6", "红色"),
                new Row("1", "黑色", "17", "紫色"),
                new Row("1", "黑色", "7", "黄色"),
            }),
        new Block(
            new[] { "iPhone15,2", "iPhone15,3" },
            new Row[]
            {
                new Row("1", "黑色", "2", "银色"),
                new Row("1", "黑色", "1", "深空黑色"),
                new Row("1", "黑色", "3", "金色"),
                new Row("1", "黑色", "17", "暗紫色"),
            }),
        new Block(
            new[] { "iPhone15,4", "iPhone15,5" },
            new Row[]
            {
                new Row("1", "黑色", "1", "黑色"),
                new Row("1", "黑色", "9", "蓝色"),
                new Row("1", "黑色", "4", "粉色"),
                new Row("1", "黑色", "7", "黄色"),
                new Row("1", "黑色", "18", "绿色"),
            }),
        new Block(
            new[] { "iPhone16,1", "iPhone16,2" },
            new Row[]
            {
                new Row("1", "黑色", "5", "原色钛金属"),
                new Row("1", "黑色", "9", "蓝色钛金属"),
                new Row("1", "黑色", "2", "白色钛金属"),
                new Row("1", "黑色", "1", "黑色钛金属"),
            }),
        new Block(
            new[] { "iPhone17,1", "iPhone17,2" },
            new Row[]
            {
                new Row("1", "黑色", "5", "原色钛金属"),
                new Row("1", "黑色", "4", "沙漠色钛金属"),
                new Row("1", "黑色", "2", "白色钛金属"),
                new Row("1", "黑色", "1", "黑色钛金属"),
            }),
        new Block(
            new[] { "iPhone17,3", "iPhone17,4" },
            new Row[]
            {
                new Row("1", "黑色", "4", "粉色"),
                new Row("1", "黑色", "18", "深青色"),
                new Row("1", "黑色", "9", "群青色"),
                new Row("1", "黑色", "2", "白色"),
                new Row("1", "黑色", "1", "黑色"),
            }),
        new Block(
            new[] { "iPhone17,5", "iPhone18,5" },
            new Row[]
            {
                new Row("1", "黑色", "2", "白色"),
                new Row("1", "黑色", "1", "黑色"),
                new Row("1", "黑色", "4", "浅粉红"),
            }),
        new Block(
            new[] { "iPhone18,1", "iPhone18,2" },
            new Row[]
            {
                new Row("1", "黑色", "2", "银色"),
                new Row("1", "黑色", "8", "星宇橙色"),
                new Row("1", "黑色", "9", "深蓝色"),
            }),
        new Block(
            new[] { "iPhone18,3" },
            new Row[]
            {
                new Row("1", "黑色", "2", "白色"),
                new Row("1", "黑色", "1", "黑色"),
                new Row("1", "黑色", "9", "青雾蓝色"),
                new Row("1", "黑色", "18", "鼠尾草绿色"),
                new Row("1", "黑色", "17", "薰衣草紫色"),
            }),
        new Block(
            new[] { "iPhone18,4" },
            new Row[]
            {
                new Row("1", "黑色", "2", "云白色"),
                new Row("1", "黑色", "1", "深空黑色"),
                new Row("1", "黑色", "9", "天蓝色"),
                new Row("1", "黑色", "3", "浅金色"),
            }),
        new Block(
            new[] { "iPhone19,2", "iPhone19,3", "iPhone19,7" },
            new Row[]
            {
                new Row("1", "黑色", "6", "勃艮第酒红色"),
                new Row("1", "黑色", "9", "冰川蓝色"),
                new Row("1", "黑色", "2", "银色"),
                new Row("1", "黑色", "1", "黑色"),
            }),
        new Block(
            new[] { "iPhone19,4" },
            new Row[]
            {
                new Row("1", "黑色", "2", "星光白色"),
                new Row("1", "黑色", "9", "夜空色"),
            }),
    };

    /// <summary>按产品类型查正面（DeviceColor）原始值对应的颜色名。</summary>
    public static string? ResolveFront(string? productType, string? raw)
        => Resolve(productType, raw, back: false);

    /// <summary>按产品类型查背面（DeviceEnclosureColor）原始值对应的颜色名。</summary>
    public static string? ResolveBack(string? productType, string? raw)
        => Resolve(productType, raw, back: true);

    private static string? Resolve(string? productType, string? raw, bool back)
    {
        if (string.IsNullOrWhiteSpace(productType) || string.IsNullOrWhiteSpace(raw))
            return null;

        var type = productType.Trim();
        var value = raw.Trim();
        foreach (var block in Blocks)
        {
            bool hasType = false;
            foreach (var item in block.ProductTypes)
            {
                if (item.Equals(type, StringComparison.OrdinalIgnoreCase))
                {
                    hasType = true;
                    break;
                }
            }
            if (!hasType) continue;

            foreach (var row in block.Rows)
            {
                var rowValue = back ? row.BackRaw : row.FrontRaw;
                var label = back ? row.BackLabel : row.FrontLabel;
                if (label.Length > 0 && rowValue.Equals(value, StringComparison.OrdinalIgnoreCase))
                    return label;
            }
            return null;
        }
        return null;
    }
}
