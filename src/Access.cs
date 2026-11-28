using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;

sealed class AccessPolicy
{
    public int version;
    public bool sharedCode = true;
    public PrintGroup[] groups = new PrintGroup[0];
    public PrintAccount[] users = new PrintAccount[0];

    public PrintAccount Find(string id)
    {
        return users.FirstOrDefault(user => user.id == id);
    }

    public HashSet<string> AllowedPrinters(PrintAccount user)
    {
        return new HashSet<string>(groups.Where(group => user.groupIds.Contains(group.id))
            .SelectMany(group => group.printers), StringComparer.OrdinalIgnoreCase);
    }

    public object ForAdmin(IEnumerable<string> printers)
    {
        return new { version = version, sharedCode = sharedCode, groups = groups,
            users = users.Select(user => new { user.id, user.name, user.enabled, user.groupIds }).ToArray(),
            printers = printers.ToArray() };
    }

    public AccessPolicy Apply(AccessUpdate edit, HashSet<string> knownPrinters)
    {
        if (edit == null || edit.groups == null || edit.users == null || edit.groups.Length > 100 || edit.users.Length > 500)
            throw new Problem(400, "用户组或用户配置无效。");
        if (edit.version != version) throw new Problem(409, "设置已更新，请重新打开用户与权限。");
        var groupIds = new HashSet<string>(StringComparer.Ordinal);
        var groupNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in edit.groups) {
            if (group == null || !ValidId(group.id) || !groupIds.Add(group.id) || group.printers == null)
                throw new Problem(400, "用户组配置无效。");
            group.name = (group.name ?? "").Trim();
            if (group.name.Length < 1 || group.name.Length > 50 || group.name.Any(char.IsControl) || !groupNames.Add(group.name))
                throw new Problem(400, "组名须为 1 至 50 个字符且不能重复。");
            if (group.printers.Any(printer => !knownPrinters.Contains(printer)))
                throw new Problem(400, "选中的打印机不可用，请刷新设置。");
            group.printers = group.printers.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        var accounts = new List<PrintAccount>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in edit.users) {
            if (row == null || row.groupIds == null || row.groupIds.Any(group => !groupIds.Contains(group)))
                throw new Problem(400, "用户所属组无效。");
            string name = (row.name ?? "").Trim();
            if (name.Length < 1 || name.Length > 32 ||
                name.Any(ch => !char.IsLetterOrDigit(ch) && ch != '_' && ch != '-' && ch != '.') || !names.Add(name))
                throw new Problem(400, "账号名须为 1 至 32 个字符且不能重复，可用字母、汉字、数字、点、下划线和短横线。");
            var old = string.IsNullOrEmpty(row.id) ? null : Find(row.id);
            if (!string.IsNullOrEmpty(row.id) && (old == null || !ids.Add(row.id)))
                throw new Problem(400, "用户编号无效，请刷新设置。");
            bool setCode = !string.IsNullOrEmpty(row.code);
            if ((old == null && !setCode) || (setCode && (row.code.Length < 8 || row.code.Length > 128 || string.IsNullOrWhiteSpace(row.code))))
                throw new Problem(400, "新用户和访问码重置需要 8 至 128 个字符的访问码。");
            var account = new PrintAccount {
                id = old == null ? Guid.NewGuid().ToString("N") : old.id,
                name = name, enabled = row.enabled, groupIds = row.groupIds.Distinct().ToArray(),
                stamp = old == null || setCode || old.enabled != row.enabled ? Guid.NewGuid().ToString("N") : old.stamp,
                salt = setCode ? RandomSalt() : old.salt
            };
            account.hash = setCode ? Hash(row.code, account.salt) : old.hash;
            accounts.Add(account);
        }
        return new AccessPolicy { version = version + 1, sharedCode = edit.sharedCode, groups = edit.groups, users = accounts.ToArray() };
    }

    public static bool ValidId(string id)
    {
        return id != null && id.Length == 32 && id.All(ch => (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f'));
    }

    static string RandomSalt()
    {
        var bytes = new byte[16];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
        return Convert.ToBase64String(bytes);
    }

    static string Hash(string code, string salt)
    {
        using (var derive = new Rfc2898DeriveBytes(code, Convert.FromBase64String(salt), 600000, HashAlgorithmName.SHA256))
            return Convert.ToBase64String(derive.GetBytes(32));
    }

    public static bool CheckCode(PrintAccount account, string code)
    {
        // Perform the same work for unknown and disabled accounts.
        string actual = Hash(code, account == null ? "AAAAAAAAAAAAAAAAAAAAAA==" : account.salt);
        string expected = account == null ? "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=" : account.hash;
        if (expected == null || expected.Length != actual.Length) return false;
        int difference = 0;
        for (int i = 0; i < actual.Length; i++) difference |= actual[i] ^ expected[i];
        return account != null && account.enabled && difference == 0;
    }
}

sealed class PrintGroup
{
    public string id;
    public string name;
    public string[] printers;
}

sealed class PrintAccount
{
    public string id;
    public string name;
    public bool enabled;
    public string[] groupIds;
    public string salt;
    public string hash;
    public string stamp;
}

sealed class AccountEdit
{
    public string id;
    public string name;
    public bool enabled;
    public string[] groupIds;
    public string code;
}

sealed class AccessUpdate
{
    public int version;
    public bool sharedCode;
    public PrintGroup[] groups;
    public AccountEdit[] users;
}
