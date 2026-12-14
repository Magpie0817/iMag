using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services.Signing;

/// <summary>证书来源分类（只影响展示与提示，签名流程完全一样）。</summary>
public enum CertKind
{
    /// <summary>企业证书（p12 + 企业描述文件，通常 ProvisionsAllDevices）。</summary>
    Enterprise,
    /// <summary>自购的开发者证书（个人 / 公司开发者账号导出）。</summary>
    Purchased,
    /// <summary>Apple ID 免费证书（7 天有效，描述文件绑定设备 UDID）。</summary>
    AppleId
}

public enum RevocationState { Unknown, Checking, Valid, Revoked }

/// <summary>
/// 一张可用于签名的证书：p12（含私钥）+ 描述文件。
///
/// 展示三件事：证书名称、类型、过期时间（过期就红字），另外附带
/// 「描述文件是否包含本机 UDID」「证书是否被吊销」—— 这三条是签名失败最常见的原因，
/// 与其等到安装时看到不可读的错误码，不如在这里先判掉。
/// </summary>
public sealed class SigningCert : INotifyPropertyChanged
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public CertKind Kind { get; set; }
    public string P12Path { get; set; } = "";
    public string ProvisionPath { get; set; } = "";

    /// <summary>p12 的密码（可能是自动探测出来的）。</summary>
    public string Password { get; set; } = "";

    /// <summary>证书主体（如 "Beijing Zhizhangyi Inc."）。</summary>
    public string Subject { get; set; } = "";

    public string? TeamId { get; set; }
    public string? TeamName { get; set; }
    public string? ProvisionName { get; set; }
    public string? AppIdPattern { get; set; }

    public DateTimeOffset? CertNotAfter { get; set; }
    public DateTimeOffset? ProvisionNotAfter { get; set; }

    public bool ProvisionsAllDevices { get; set; }
    public List<string> Devices { get; set; } = new();

    /// <summary>导入时间（列表排序用）。</summary>
    public DateTimeOffset ImportedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>证书本体（含私钥），不参与序列化。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public X509Certificate2? LeafCertificate { get; set; }

    /// <summary>p12 里附带的中间证书，签 CMS 时一起带上。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public X509Certificate2Collection Chain { get; } = new();

    private RevocationState _revocation = RevocationState.Unknown;
    public RevocationState Revocation
    {
        get => _revocation;
        set
        {
            if (_revocation == value) return;
            _revocation = value;
            Raise(nameof(Revocation));
            Raise(nameof(StatusText));
            Raise(nameof(StatusBrush));
            Raise(nameof(ExpiryText));
        }
    }

    // ---- 判定 ----

    public bool CertExpired => CertNotAfter is { } d && d < DateTimeOffset.Now;

    public bool ProvisionExpired => ProvisionNotAfter is { } d && d < DateTimeOffset.Now;

    /// <summary>证书本身还能用（没过期、没被吊销）。描述文件另算。</summary>
    public bool CertUsable => !CertExpired && Revocation != RevocationState.Revoked && File.Exists(P12Path);

    // ---- 展示 ----

    public string Title => string.IsNullOrWhiteSpace(Subject) ? "（未知证书）" : Subject;

    public string KindText => Kind switch
    {
        CertKind.Enterprise => "企业证书",
        CertKind.Purchased => "自购证书",
        _ => "Apple ID"
    };

    /// <summary>「2026-07-18 已过期」/「2027-03-01（剩 112 天）」。</summary>
    public string ExpiryText
    {
        get
        {
            if (CertNotAfter is not { } d) return "有效期未知";
            var day = d.ToLocalTime().ToString("yyyy-MM-dd");
            if (CertExpired) return day + " 已过期";
            if (Revocation == RevocationState.Revoked) return day + " | 已被吊销";
            return day + $"（剩 {Math.Max(0, (int)(d - DateTimeOffset.Now).TotalDays)} 天）";
        }
    }

    public string StatusText
    {
        get
        {
            if (Revocation == RevocationState.Revoked) return "证书已被吊销";
            if (CertExpired) return "证书已过期";
            if (ProvisionExpired) return "描述文件已过期";
            if (Revocation == RevocationState.Valid) return "证书有效";
            return "证书有效（吊销状态未核对）";
        }
    }

    /// <summary>过期 / 吊销用红字（与截图一致），其余用次要色。</summary>
    public Microsoft.UI.Xaml.Media.Brush StatusBrush
    {
        get
        {
            bool bad = CertExpired || Revocation == RevocationState.Revoked || ProvisionExpired;
            return bad
                ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.IndianRed)
                : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Gray);
        }
    }

    public bool MatchesDevice(string? udid)
    {
        if (ProvisionsAllDevices) return true;
        if (Devices.Count == 0) return true;      // 没登记设备（App Store 类型），不做限制
        if (string.IsNullOrEmpty(udid)) return false;
        return Devices.Any(d => string.Equals(d, udid, StringComparison.OrdinalIgnoreCase));
    }

    public string DeviceHint(string? udid)
    {
        if (ProvisionsAllDevices) return "企业证书：不限制设备";
        if (Devices.Count == 0) return "描述文件未绑定设备";
        if (string.IsNullOrEmpty(udid)) return $"描述文件已绑定 {Devices.Count} 台设备（当前未连接设备）";
        return MatchesDevice(udid)
            ? $"描述文件已包含当前设备（共 {Devices.Count} 台）"
            : $"描述文件不包含当前设备（共 {Devices.Count} 台），免费证书需要用这台设备重新申请";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 签名证书仓库：p12 / 描述文件拷进本地目录，索引存 JSON，密码用 DPAPI 加密。
///
/// 为什么要拷一份：用户从下载目录导入证书后往往会把原文件删掉 / 移动，
/// 下次签名就找不到 p12 了。拷进来之后这台机器上就一直可用。
/// </summary>
public static class SigningCertStore
{
    private static readonly object Gate = new();
    private static bool _loaded;

    public static string RootDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iMag", "Signing");

    private static string IndexPath => Path.Combine(RootDir, "index.json");

    public static System.Collections.ObjectModel.ObservableCollection<SigningCert> Certs { get; } = new();

    /// <summary>
    /// 导入时要试的常见密码。企业证书 / 一些签名服务导出的 p12 常用这些，
    /// 先自动试一遍，省得每次都要用户手输。
    /// </summary>
    public static readonly string[] CommonPasswords =
    {
        "1", "123456", "123", "1234", "12345", "12345678",
        "111111", "000000", "888888", "666666",
        "password", "apple", "abc123", "P@ssw0rd", "qwer1234", ""
    };

    public static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_loaded) return;
            _loaded = true;
            try { LoadCore(); }
            catch (Exception ex) { App.Log("读取签名证书索引失败: " + ex.Message); }
        }
    }

    private sealed class IndexEntry
    {
        public string Id { get; set; } = "";
        public int Kind { get; set; }
        public string P12 { get; set; } = "";
        public string Provision { get; set; } = "";
        public string Password { get; set; } = "";
        public bool Remember { get; set; } = true;
    }

    private sealed class IndexFile
    {
        public List<IndexEntry> Certs { get; set; } = new();
    }

    private static void LoadCore()
    {
        Directory.CreateDirectory(RootDir);
        if (!File.Exists(IndexPath)) return;

        IndexFile? index;
        try
        {
            index = System.Text.Json.JsonSerializer.Deserialize<IndexFile>(File.ReadAllText(IndexPath));
        }
        catch (Exception ex)
        {
            App.Log("签名证书索引损坏（忽略）: " + ex.Message);
            return;
        }
        if (index?.Certs == null) return;

        foreach (var e in index.Certs)
        {
            try
            {
                var p12 = Path.Combine(RootDir, e.P12);
                var provision = string.IsNullOrEmpty(e.Provision) ? "" : Path.Combine(RootDir, e.Provision);
                if (!File.Exists(p12)) continue;

                var pass = e.Remember ? Dpapi.Unprotect(e.Password) : "";
                var cert = ReadCertificate(p12, pass, string.IsNullOrEmpty(provision) ? null : provision, (CertKind)e.Kind);
                if (cert == null) continue;
                cert.Id = string.IsNullOrEmpty(e.Id) ? cert.Id : e.Id;
                cert.Password = pass;
                Certs.Add(cert);
            }
            catch (Exception ex)
            {
                App.Log("加载签名证书失败（跳过）: " + ex.Message);
            }
        }
    }

    private static void SaveIndex()
    {
        try
        {
            Directory.CreateDirectory(RootDir);
            var file = new IndexFile();
            foreach (var c in Certs)
            {
                file.Certs.Add(new IndexEntry
                {
                    Id = c.Id,
                    Kind = (int)c.Kind,
                    P12 = Path.GetFileName(c.P12Path),
                    Provision = string.IsNullOrEmpty(c.ProvisionPath) ? "" : Path.GetFileName(c.ProvisionPath),
                    Password = Dpapi.Protect(c.Password ?? ""),
                    Remember = true
                });
            }
            File.WriteAllText(IndexPath, System.Text.Json.JsonSerializer.Serialize(file,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            App.Log("保存签名证书索引失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 读取一张证书（p12 + 可选描述文件）。
    /// 密码不对时返回 null（由调用方决定是继续试下一个还是提示用户）。
    /// </summary>
    public static SigningCert? ReadCertificate(string p12Path, string password, string? provisionPath, CertKind kind)
    {
        X509Certificate2Collection? bag = null;
        X509Certificate2? leaf = null;
        try
        {
            bag = new X509Certificate2Collection();
            bag.Import(p12Path, password,
                X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
            leaf = bag.Cast<X509Certificate2>().FirstOrDefault(c => c.HasPrivateKey)
                   ?? bag.Cast<X509Certificate2>().FirstOrDefault();
        }
        catch
        {
            return null;
        }

        if (leaf == null) return null;

        var cert = new SigningCert
        {
            Kind = kind,
            P12Path = p12Path,
            ProvisionPath = provisionPath ?? "",
            Password = password,
            Subject = leaf.GetNameInfo(X509NameType.SimpleName, false),
            CertNotAfter = leaf.NotAfter.ToUniversalTime(),
        };

        try { cert.TeamId = ExtractOu(leaf.Subject); } catch { }

        if (!string.IsNullOrEmpty(provisionPath) && File.Exists(provisionPath))
        {
            var profile = MobileProvision.TryParse(File.ReadAllBytes(provisionPath));
            if (profile != null)
            {
                cert.ProvisionName = profile.Name;
                cert.ProvisionNotAfter = profile.Expiration;
                cert.ProvisionsAllDevices = profile.ProvisionsAllDevices;
                cert.Devices = profile.Devices.ToList();
                cert.AppIdPattern = profile.BundleIdPattern;
                if (string.IsNullOrEmpty(cert.TeamId)) cert.TeamId = profile.TeamId;
                cert.TeamName = profile.TeamName;

                // 企业证书没填 OU 时用描述文件里的主体名，列表里更好认
                if (string.IsNullOrWhiteSpace(cert.Subject) || cert.Subject.Length <= 2)
                    cert.Subject = profile.TeamName ?? profile.Name ?? cert.Subject;
            }
        }

        // 类型兜底修正：ProvisionsAllDevices 一定是企业证书
        if (cert.ProvisionsAllDevices) cert.Kind = CertKind.Enterprise;
        else if (cert.Devices.Count > 0 && kind == CertKind.Enterprise) cert.Kind = CertKind.AppleId;

        foreach (var c in bag)
            if (c.Thumbprint != leaf.Thumbprint) cert.Chain.Add(c);
        cert.LeafCertificate = leaf;

        return cert;
    }

    /// <summary>从 Subject 里抠出 OU —— Apple 开发者证书的 OU 就是 Team ID。</summary>
    private static string? ExtractOu(string? subject)
    {
        if (string.IsNullOrEmpty(subject)) return null;
        foreach (var part in subject.Split(','))
        {
            var t = part.Trim();
            if (t.StartsWith("OU=", StringComparison.OrdinalIgnoreCase)) return t[3..];
        }
        return null;
    }

    /// <summary>把 p12 / 描述文件拷进仓库目录并入库。</summary>
    public static SigningCert Add(string p12Path, string? provisionPath, string password, CertKind kind,
        X509Certificate2? leaf, IEnumerable<X509Certificate2>? chain)
    {
        Directory.CreateDirectory(RootDir);
        var id = Guid.NewGuid().ToString("N");
        var p12Copy = Path.Combine(RootDir, id + ".p12");
        File.Copy(p12Path, p12Copy, true);

        var provCopy = "";
        if (!string.IsNullOrEmpty(provisionPath) && File.Exists(provisionPath))
        {
            provCopy = Path.Combine(RootDir, id + ".mobileprovision");
            File.Copy(provisionPath, provCopy, true);
        }

        var cert = ReadCertificate(p12Copy, password, string.IsNullOrEmpty(provCopy) ? null : provCopy, kind)
                   ?? throw new InvalidOperationException("证书读取失败");

        cert.Id = id;
        if (leaf != null)
        {
            cert.LeafCertificate = leaf;
            cert.Chain.Clear();
            if (chain != null)
                foreach (var c in chain)
                    if (c.Thumbprint != leaf.Thumbprint) cert.Chain.Add(c);
        }

        Certs.Insert(0, cert);
        SaveIndex();
        return cert;
    }

    public static void Remove(SigningCert cert)
    {
        Certs.Remove(cert);
        try { if (File.Exists(cert.P12Path) && cert.P12Path.StartsWith(RootDir, StringComparison.OrdinalIgnoreCase)) File.Delete(cert.P12Path); } catch { }
        try { if (File.Exists(cert.ProvisionPath) && cert.ProvisionPath.StartsWith(RootDir, StringComparison.OrdinalIgnoreCase)) File.Delete(cert.ProvisionPath); } catch { }
        SaveIndex();
    }

    /// <summary>核对吊销状态（联网查 CRL/OCSP）。失败就是「未知」，不影响签名。</summary>
    public static async Task CheckRevocationAsync(SigningCert cert, TimeSpan timeout)
    {
        if (cert.LeafCertificate == null) return;
        cert.Revocation = RevocationState.Checking;

        var task = Task.Run(() =>
        {
            try
            {
                using var chain = new X509Chain();
                chain.ChainPolicy.RevocationMode = X509RevocationMode.Online;
                chain.ChainPolicy.RevocationFlag = X509RevocationFlag.EndCertificateOnly;
                chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
                chain.ChainPolicy.UrlRetrievalTimeout = timeout;
                foreach (var c in cert.Chain) chain.ChainPolicy.ExtraStore.Add(c);

                chain.Build(cert.LeafCertificate);

                bool revoked = false, unknown = false;
                foreach (var status in chain.ChainStatus)
                {
                    if (status.Status.HasFlag(X509ChainStatusFlags.Revoked)) revoked = true;
                    else if (status.Status.HasFlag(X509ChainStatusFlags.RevocationStatusUnknown)
                             || status.Status.HasFlag(X509ChainStatusFlags.OfflineRevocation)
                             || status.Status.HasFlag(X509ChainStatusFlags.UntrustedRoot)) unknown = true;
                }
                return revoked ? RevocationState.Revoked
                     : unknown ? RevocationState.Unknown
                     : RevocationState.Valid;
            }
            catch (Exception ex)
            {
                App.Log("核对证书吊销状态失败: " + ex.Message);
                return RevocationState.Unknown;
            }
        });

        var finished = await Task.WhenAny(task, Task.Delay(timeout)).ConfigureAwait(true);
        cert.Revocation = finished == task ? await task.ConfigureAwait(true) : RevocationState.Unknown;
    }
}

/// <summary>
/// DPAPI（当前用户）加解密，用来在本地保存 p12 密码。
/// 不用明文 —— 证书目录一旦被拷走，明文密码等于把私钥一起送人。
/// </summary>
internal static class Dpapi
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DATA_BLOB pDataIn, string? szDataDescr,
        IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    public static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        try
        {
            var bytes = Encoding.UTF8.GetBytes(plain);
            var input = new DATA_BLOB { cbData = bytes.Length, pbData = Marshal.AllocHGlobal(bytes.Length) };
            try
            {
                Marshal.Copy(bytes, 0, input.pbData, bytes.Length);
                if (!CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                        CRYPTPROTECT_UI_FORBIDDEN, out var output))
                    return "";
                try
                {
                    var result = new byte[output.cbData];
                    Marshal.Copy(output.pbData, result, 0, output.cbData);
                    return Convert.ToBase64String(result);
                }
                finally { LocalFree(output.pbData); }
            }
            finally { Marshal.FreeHGlobal(input.pbData); }
        }
        catch (Exception ex)
        {
            App.Log("加密证书密码失败（不保存密码）: " + ex.Message);
            return "";
        }
    }

    public static string Unprotect(string cipher)
    {
        if (string.IsNullOrEmpty(cipher)) return "";
        try
        {
            var bytes = Convert.FromBase64String(cipher);
            var input = new DATA_BLOB { cbData = bytes.Length, pbData = Marshal.AllocHGlobal(bytes.Length) };
            try
            {
                Marshal.Copy(bytes, 0, input.pbData, bytes.Length);
                if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                        CRYPTPROTECT_UI_FORBIDDEN, out var output))
                    return "";
                try
                {
                    var result = new byte[output.cbData];
                    Marshal.Copy(output.pbData, result, 0, output.cbData);
                    return Encoding.UTF8.GetString(result);
                }
                finally { LocalFree(output.pbData); }
            }
            finally { Marshal.FreeHGlobal(input.pbData); }
        }
        catch
        {
            return "";
        }
    }
}
