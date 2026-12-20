using System;
using System.Collections.Generic;
using System.Linq;

namespace iMag.Services;

public sealed record ShshDeviceProfile(
    string Model,
    string Board,
    string Platform,
    int ChipId,
    int BoardId,
    bool SkipIos10Plus)
{
    public string CertificateTailResource => Platform + ".bin";

    public string Display => $"{Model}  {DeviceModelMap.Resolve(Model).Name}";
}

public sealed record ShshModelChoice(string Model, string Display);

public enum ShshDeviceKind
{
    IPhone,
    IPad,
    IPodTouch
}

public sealed record ShshDeviceCategory(
    ShshDeviceKind Kind,
    string Display,
    IReadOnlyList<ShshModelChoice> Models);

public static class ShshDeviceProfiles
{
    // 32 位补全名单。有意不包含：
    //   iPhone1,1 / iPod1,1            没有 SHSH 验证机制
    //   iPhone1,2 / iPod2,1            不需要 SHSH 就可以自由刷机
    // A7~A11 的 64 位机型由 Arm64ModelChoices 单独提供；A12 及以上不开放。
    private static readonly ShshDeviceProfile[] Items =
    {
        new("iPhone2,1", "n88ap", "s5l8920x", 35104, 0, false),
        new("iPhone3,1", "n90ap", "s5l8930x", 35120, 0, false),
        new("iPhone3,2", "n90bap", "s5l8930x", 35120, 4, false),
        new("iPhone3,3", "n92ap", "s5l8930x", 35120, 6, false),
        new("iPhone4,1", "n94ap", "s5l8940x", 35136, 8, false),
        new("iPhone5,1", "n41ap", "s5l8950x", 35152, 0, true),
        new("iPhone5,2", "n42ap", "s5l8950x", 35152, 2, true),
        new("iPhone5,3", "n48ap", "s5l8950x", 35152, 10, true),
        new("iPhone5,4", "n49ap", "s5l8950x", 35152, 14, true),

        new("iPad1,1", "k48ap", "s5l8930x", 35120, 2, false),
        new("iPad2,1", "k93ap", "s5l8940x", 35136, 4, false),
        new("iPad2,2", "k94ap", "s5l8940x", 35136, 6, false),
        new("iPad2,3", "k95ap", "s5l8940x", 35136, 2, false),
        new("iPad2,4", "k93aap", "s5l8942x", 35138, 6, false),
        new("iPad2,5", "p105ap", "s5l8942x", 35138, 10, false),
        new("iPad2,6", "p106ap", "s5l8942x", 35138, 12, false),
        new("iPad2,7", "p107ap", "s5l8942x", 35138, 14, false),
        new("iPad3,1", "j1ap", "s5l8945x", 35141, 0, false),
        new("iPad3,2", "j2ap", "s5l8945x", 35141, 2, false),
        new("iPad3,3", "j2aap", "s5l8945x", 35141, 4, false),
        new("iPad3,4", "p101ap", "s5l8955x", 35157, 0, true),
        new("iPad3,5", "p102ap", "s5l8955x", 35157, 2, true),
        new("iPad3,6", "p103ap", "s5l8955x", 35157, 4, true),

        new("iPod3,1", "n18ap", "s5l8922x", 35106, 2, false),
        new("iPod4,1", "n81ap", "s5l8930x", 35120, 8, false),
        new("iPod5,1", "n78ap", "s5l8942x", 35138, 0, false),
    };

    private static readonly Dictionary<string, ShshDeviceProfile> ByModel =
        Items.ToDictionary(profile => profile.Model, StringComparer.OrdinalIgnoreCase);

    // 这些型号即使以后被错误地加入上面的列表，也不应该出现在手动选择框或自动识别里。
    private static readonly HashSet<string> ExcludedModels = new(StringComparer.OrdinalIgnoreCase)
    {
        "iPhone1,1", "iPhone1,2",
        "iPod1,1", "iPod1,2", "iPod2,1",
    };

    public static IReadOnlyList<ShshDeviceProfile> All => Items;

    public static IReadOnlyList<ShshModelChoice> ModelChoices { get; } = Items
        .Where(profile => !ExcludedModels.Contains(profile.Model))
        .Select(profile => new ShshModelChoice(profile.Model, profile.Display))
        .ToArray();

    /// <summary>
    /// 64 位爱思原始 SHSH 支持的机型：A7 ~ A11（iPhone 5s 到 iPhone 8 / X 这一代）。
    /// A12 及以上不开放（不进入此列表，也不参与自动识别）。
    /// </summary>
    public static IReadOnlyList<ShshModelChoice> Arm64ModelChoices { get; } = BuildArm64ModelChoices();

    private static readonly IReadOnlyList<ShshModelChoice> SupportedModelChoices =
        ModelChoices.Concat(Arm64ModelChoices)
            .Where(choice => !ExcludedModels.Contains(choice.Model))
            .ToArray();

    /// <summary>
    /// 手动选择流程：先选 iPhone / iPad / iPod touch，再选该类别下按标识符排序的型号。
    /// 型号列表里同时包含 32 位补全机型和 A7~A11 的 64 位机型；选完型号后再由服务判断走 32 位还是 64 位。
    /// </summary>
    public static IReadOnlyList<ShshDeviceCategory> Categories { get; } = BuildCategories();

    /// <summary>全部分类展开后的机型（按类别、再按标识符排序），保留给非 UI 逻辑使用。</summary>
    public static IReadOnlyList<ShshModelChoice> AllModelChoices { get; } =
        Categories.SelectMany(category => category.Models).ToArray();

    public static bool IsSupportedArm64(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return false;
        string value = model.Trim();
        return Arm64ModelChoices.Any(choice =>
            string.Equals(choice.Model, value, StringComparison.OrdinalIgnoreCase));
    }

    private static ShshModelChoice[] BuildArm64ModelChoices()
    {
        var result = new List<ShshModelChoice>();
        foreach ((string productType, string name) in DeviceModelMap.All())
        {
            // 旧的真正 32 位机型（以及本功能排除的 iPhone1,1 等）不属于 64 位列表。
            if (DeviceModelMap.IsLegacy32Bit(productType)) continue;

            string cpu = DeviceModelMap.Resolve(productType).Cpu;
            if (!IsArm64A7ToA11Cpu(cpu)) continue;
            if (ExcludedModels.Contains(productType)) continue;

            result.Add(new ShshModelChoice(productType, $"{productType}  {name}"));
        }

        return SortByCategoryAndIdentifier(result);
    }

    private static ShshDeviceCategory[] BuildCategories()
    {
        return new[]
        {
            new ShshDeviceCategory(ShshDeviceKind.IPhone, "iPhone",
                ModelsOf(ShshDeviceKind.IPhone)),
            new ShshDeviceCategory(ShshDeviceKind.IPad, "iPad",
                ModelsOf(ShshDeviceKind.IPad)),
            new ShshDeviceCategory(ShshDeviceKind.IPodTouch, "iPod touch",
                ModelsOf(ShshDeviceKind.IPodTouch)),
        };
    }

    private static ShshModelChoice[] ModelsOf(ShshDeviceKind kind)
        => SortByIdentifier(SupportedModelChoices.Where(choice => KindOf(choice.Model) == kind));

    private static ShshModelChoice[] SortByCategoryAndIdentifier(IEnumerable<ShshModelChoice> choices)
        => choices
            .OrderBy(choice => KindOrder(KindOf(choice.Model)))
            .ThenBy(choice => IdentifierKey(choice.Model).Major)
            .ThenBy(choice => IdentifierKey(choice.Model).Minor)
            .ThenBy(choice => choice.Model, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static ShshModelChoice[] SortByIdentifier(IEnumerable<ShshModelChoice> choices)
        => choices
            .OrderBy(choice => IdentifierKey(choice.Model).Major)
            .ThenBy(choice => IdentifierKey(choice.Model).Minor)
            .ThenBy(choice => choice.Model, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static ShshDeviceKind KindOf(string model)
    {
        if (model.StartsWith("iPhone", StringComparison.OrdinalIgnoreCase))
            return ShshDeviceKind.IPhone;
        if (model.StartsWith("iPad", StringComparison.OrdinalIgnoreCase))
            return ShshDeviceKind.IPad;
        return ShshDeviceKind.IPodTouch;
    }

    private static int KindOrder(ShshDeviceKind kind) => kind switch
    {
        ShshDeviceKind.IPhone => 0,
        ShshDeviceKind.IPad => 1,
        ShshDeviceKind.IPodTouch => 2,
        _ => 3,
    };

    private static (int Major, int Minor) IdentifierKey(string model)
    {
        int i = 0;
        while (i < model.Length && !char.IsDigit(model[i])) i++;

        int major = 0;
        while (i < model.Length && char.IsDigit(model[i]))
        {
            major = major * 10 + (model[i] - '0');
            i++;
        }

        int minor = 0;
        if (i < model.Length && model[i] == ',')
        {
            i++;
            while (i < model.Length && char.IsDigit(model[i]))
            {
                minor = minor * 10 + (model[i] - '0');
                i++;
            }
        }

        return (major, minor);
    }

    private static bool IsArm64A7ToA11Cpu(string? cpu)
    {
        if (string.IsNullOrWhiteSpace(cpu)) return false;
        return cpu.StartsWith("A7", StringComparison.OrdinalIgnoreCase) ||
               cpu.StartsWith("A8", StringComparison.OrdinalIgnoreCase) ||
               cpu.StartsWith("A9", StringComparison.OrdinalIgnoreCase) ||
               cpu.StartsWith("A10", StringComparison.OrdinalIgnoreCase) ||
               cpu.StartsWith("A11", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryGet(string? model, out ShshDeviceProfile profile)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            profile = null!;
            return false;
        }

        return ByModel.TryGetValue(model.Trim(), out profile!);
    }
}
