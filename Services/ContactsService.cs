using System;
using System.Collections.Generic;
using System.Linq;

namespace iMag.Services;

/// <summary>一条联系人（已把电话 / 邮箱拍平成字符串，界面直接绑）。</summary>
public sealed class ContactItem
{
    public long Id { get; init; }
    public string Name { get; init; } = "";
    public string Organization { get; init; } = "";
    public IReadOnlyList<string> PhoneList { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> EmailList { get; init; } = Array.Empty<string>();

    /// <summary>头像占位：中文取第一个字，英文取首字母大写。</summary>
    public string Initial
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Name)) return "?";
            var c = Name.Trim()[0];
            return char.ToUpperInvariant(c).ToString();
        }
    }

    public string Phones => Join(PhoneList);
    public string Emails => Join(EmailList);

    /// <summary>列表第二行：优先电话，其次邮箱，再退到公司。</summary>
    public string Subtitle
    {
        get
        {
            if (PhoneList.Count > 0) return Phones;
            if (EmailList.Count > 0) return Emails;
            return Organization;
        }
    }

    public string Tooltip
    {
        get
        {
            var parts = new List<string> { Name };
            if (!string.IsNullOrWhiteSpace(Organization)) parts.Add(Organization);
            parts.AddRange(PhoneList);
            parts.AddRange(EmailList);
            return string.Join("\n", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
        }
    }

    private static string Join(IReadOnlyList<string> list)
    {
        if (list.Count == 0) return "";
        if (list.Count <= 2) return string.Join(" / ", list);
        return string.Join(" / ", list.Take(2)) + $" 等 {list.Count} 个";
    }
}

/// <summary>通讯录读取结果（含失败原因，界面直接显示，不用另建状态机）。</summary>
public sealed class ContactsSnapshot
{
    public List<ContactItem> Items { get; init; } = new();
    public string? Error { get; init; }
    public string Source { get; init; } = "";
}

/// <summary>
/// 通讯录读取。
///
/// 数据来源是本机备份里的 <c>HomeDomain/Library/AddressBook/AddressBook.sqlitedb</c>。
/// 设备侧拿不到这份库（见 <see cref="BackupReader"/> 的说明），所以这里只读备份、不改设备。
/// 表结构按 iOS 的 ABPerson / ABMultiValue 解析，缺列时自动跳过 —— 不同 iOS 版本列名有增减。
/// </summary>
public static class ContactsService
{
    private const int MaxContacts = 5000;

    public static ContactsSnapshot Load(string? udid)
    {
        var backup = BackupReader.Find(udid);
        if (backup == null)
        {
            return new ContactsSnapshot
            {
                Error = "本机还没有 iPhone 备份。通讯录数据库属于设备的 HomeDomain，未越狱时只能从备份读取：\n"
                      + "用 iTunes / 访达（或 Apple Devices）做一次本电脑备份，然后回来点刷新即可。\n"
                      + "查找位置：" + BackupReader.DescribeSearchRoots()
            };
        }

        var dbPath = BackupReader.ExtractToCache(backup, "HomeDomain",
            "Library/AddressBook/AddressBook.sqlitedb", out var error);
        if (dbPath == null)
        {
            return new ContactsSnapshot { Error = error, Source = backup.Root };
        }

        using var db = SqliteDb.Open(dbPath);
        if (db == null)
        {
            return new ContactsSnapshot
            {
                Error = "备份里的通讯录库打不开：备份可能启用了加密，或文件被占用。",
                Source = backup.Root
            };
        }

        if (!db.HasTable("ABPerson"))
        {
            return new ContactsSnapshot
            {
                Error = "备份里没有联系人表（ABPerson）：这台设备可能从未同步过通讯录。",
                Source = backup.Root
            };
        }

        var cols = db.Columns("ABPerson");
        string Pick(params string[] names)
        {
            var hit = names.FirstOrDefault(cols.Contains);
            return hit == null ? "''" : $"COALESCE(\"{hit}\", '')";
        }

        var sql = "SELECT ROWID, "
                + Pick("First") + ", " + Pick("Last") + ", "
                + Pick("Organization", "Company") + ", "
                + Pick("Nickname") + ", " + Pick("Name")
                + " FROM ABPerson ORDER BY ROWID";

        var people = new Dictionary<long, PersonBuilder>();
        db.Query(sql, row =>
        {
            long id = row.Int(0);
            var first = (row.Text(1) ?? "").Trim();
            var last = (row.Text(2) ?? "").Trim();
            var org = (row.Text(3) ?? "").Trim();
            var nick = (row.Text(4) ?? "").Trim();
            var full = (row.Text(5) ?? "").Trim();

            people[id] = new PersonBuilder
            {
                Id = id,
                Name = ComposeName(first, last, org, nick, full),
                Organization = org
            };
        });

        FillMultiValues(db, people);

        var items = people.Values
            .Where(p => !string.IsNullOrWhiteSpace(p.Name))
            .Take(MaxContacts)
            .Select(p => new ContactItem
            {
                Id = p.Id,
                Name = p.Name,
                Organization = p.Organization,
                PhoneList = p.Phones,
                EmailList = p.Emails
            })
            .OrderBy(c => c.Name, StringComparer.CurrentCulture)
            .ToList();

        App.Log($"通讯录：从备份读到 {items.Count} 条（{backup.Udid}）");
        return new ContactsSnapshot { Items = items, Source = backup.Root };
    }

    /// <summary>电话 / 邮箱存在 ABMultiValue 里，按 record_id 挂回联系人。</summary>
    private static void FillMultiValues(SqliteDb db, Dictionary<long, PersonBuilder> people)
    {
        if (!db.HasTable("ABMultiValue")) return;

        var cols = db.Columns("ABMultiValue");
        var recordCol = cols.FirstOrDefault(c => c is "record_id" or "recordid" or "owner_id");
        var propCol = cols.FirstOrDefault(c => c is "property" or "property_id");
        var valueCol = cols.FirstOrDefault(c => c is "value" or "value_text");
        if (recordCol == null || propCol == null || valueCol == null) return;

        db.Query($"SELECT \"{recordCol}\", \"{propCol}\", \"{valueCol}\" FROM ABMultiValue", row =>
        {
            long owner = row.Int(0);
            long prop = row.Int(1);
            if (!people.TryGetValue(owner, out var person)) return;

            // 只收文本：地址是二进制 blob，硬转字符串会拿到乱码
            if (row.Type(2) != 3) return;
            var value = row.Text(2)?.Trim();
            if (string.IsNullOrWhiteSpace(value)) return;

            switch (prop)
            {
                case 3:   // kABPersonPhoneProperty
                    if (!person.Phones.Contains(value)) person.Phones.Add(value);
                    break;
                case 4:   // kABPersonEmailProperty
                    if (!person.Emails.Contains(value)) person.Emails.Add(value);
                    break;
            }
        });
    }

    /// <summary>拼显示名：中文把姓放前面，英文保持「名 姓」；都没有就退到公司 / 昵称 / 全名。</summary>
    private static string ComposeName(string first, string last, string org, string nick, string full)
    {
        string name;
        if (last.Length > 0 && first.Length > 0)
            name = IsCjk(last[0]) ? last + first : first + " " + last;
        else
            name = (first + " " + last).Trim();

        if (name.Length == 0) name = full;
        if (name.Length == 0) name = org;
        if (name.Length == 0) name = nick;
        return name.Trim();
    }

    private static bool IsCjk(char c) => c >= 0x4E00 && c <= 0x9FFF;

    private sealed class PersonBuilder
    {
        public long Id { get; init; }
        public string Name { get; set; } = "";
        public string Organization { get; set; } = "";
        public List<string> Phones { get; } = new();
        public List<string> Emails { get; } = new();
    }
}
