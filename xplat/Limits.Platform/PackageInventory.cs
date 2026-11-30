using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DesktopWidgets.Limits.Platform;

public sealed record PackageInventory(string Version, Dictionary<string, string> Files)
{
    public const string FileName = "app-files.json";
    public const string MacBundle = "Лимиты.app";
    public static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public static void VerifyFile(string path, string hash, long? size = null)
    {
        if ((size.HasValue && new FileInfo(path).Length != size) || !ReleaseAsset.IsHash(hash) ||
            !Hash(path).Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Не совпадает размер или SHA-256 файла " + Path.GetFileName(path));
    }

    static void CheckRelative(string name)
    {
        if (name.Split('/').Any(part => part.Length == 0 || part is "." or ".." ||
            part.Any(c => char.IsControl(c) || "<>:\"\\|?*".Contains(c)) || part.EndsWith('.') || part.EndsWith(' ') ||
            Regex.IsMatch(part, @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(\.|$)", RegexOptions.IgnoreCase)))
            throw new InvalidDataException("Недопустимый путь в архиве.");
    }

    public static void CheckZip(string path, bool mac)
    {
        using var zip = ZipFile.OpenRead(path);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var links = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long expanded = 0;
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName.TrimEnd('/');
            CheckRelative(name);
            int kind = (entry.ExternalAttributes >> 16) & 0xf000;
            if (mac && kind == 0xa000)
            {
                if (!name.StartsWith(MacBundle + "/", StringComparison.Ordinal) || entry.Length is < 1 or > 4096)
                    throw new InvalidDataException("Некорректная ссылка в бандле.");
                using var reader = new StreamReader(entry.Open(), new UTF8Encoding(false, true));
                links.Add(name.Normalize(), reader.ReadToEnd().Normalize());
            }
            else if (kind is not (0 or 0x4000 or 0x8000))
                throw new InvalidDataException("Неподдерживаемый тип файла.");
            if ((entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                !seen.Add(name.Normalize()) || seen.Count > 4096 || (expanded = checked(expanded + entry.Length)) > 1024L * 1024 * 1024 ||
                (mac && name != FileName && name != MacBundle && !name.StartsWith(MacBundle + "/", StringComparison.Ordinal)))
                throw new InvalidDataException("Неподдерживаемая структура архива.");
        }
        foreach (string name in seen)
        {
            for (int slash = name.IndexOf('/'); slash >= 0; slash = name.IndexOf('/', slash + 1))
                if (links.ContainsKey(name[..slash])) throw new InvalidDataException("Запись файла через ссылку запрещена.");
        }
        foreach (string name in links.Keys) ResolveLink(name, links);
    }

    static void ResolveLink(string name, Dictionary<string, string> links)
    {
        var path = name.Split('/').SkipLast(1).ToList();
        var pending = new Queue<string>(links[name].Split('/'));
        int hops = 0;
        while (pending.TryDequeue(out string part))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (path.Count <= 1) throw new InvalidDataException("Ссылка ведёт за пределы бандла.");
                path.RemoveAt(path.Count - 1);
                continue;
            }
            CheckRelative(part);
            path.Add(part);
            if (!links.TryGetValue(string.Join('/', path), out string target)) continue;
            if (++hops > 40) throw new InvalidDataException("Циклическая ссылка.");
            path.RemoveAt(path.Count - 1);
            pending = new Queue<string>(target.Split('/').Concat(pending));
        }
    }

    public static PackageInventory Read(string path, string rid)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        string version = root.GetProperty("version").GetString();
        if (root.GetProperty("product").GetString() != "limits-xplat" || root.GetProperty("rid").GetString() != rid ||
            !ReleaseAsset.IsStable(version)) throw new InvalidDataException("Архив другого продукта, версии или платформы.");
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in root.GetProperty("files").EnumerateObject())
        {
            CheckRelative(entry.Name);
            if (rid == "win-x64" && !IsWindowsAppFile(entry.Name))
                throw new InvalidDataException("Файл вне состава приложения: " + entry.Name);
            string hash = entry.Value.GetString();
            if (!ReleaseAsset.IsHash(hash) || !files.TryAdd(entry.Name, hash))
                throw new InvalidDataException("Некорректный список файлов.");
        }
        if (!files.ContainsKey(rid == "win-x64" ? "LimitsXplat.exe" : "Contents/MacOS/LimitsXplat"))
            throw new InvalidDataException("В архиве отсутствует приложение.");
        return new(version, files);
    }

    // Format v1 Windows packages are single-file publishes plus legal notices.
    static bool IsWindowsAppFile(string name) =>
        name is "LimitsXplat.exe" or "LICENSE.txt" || name.StartsWith("Notices/", StringComparison.Ordinal);

    public void VerifyPayload(string directory, bool mac)
    {
        var actual = new HashSet<string>(StringComparer.Ordinal);
        void Walk(DirectoryInfo folder)
        {
            foreach (var item in folder.EnumerateFileSystemInfos())
            {
                string name = Path.GetRelativePath(directory, item.FullName).Replace('\\', '/');
                if (!mac && name == FileName) continue;
                if (item.LinkTarget is {} target)
                {
                    if (!mac || !Files.TryGetValue(name, out var hash) ||
                        !Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target))).Equals(hash, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Изменена ссылка: " + name);
                }
                else if (item is DirectoryInfo subdirectory) { Walk(subdirectory); continue; }
                else if (Files.TryGetValue(name, out var hash)) VerifyFile(item.FullName, hash);
                actual.Add(name);
            }
        }
        Walk(new DirectoryInfo(directory));
        if (!actual.SetEquals(Files.Keys)) throw new InvalidDataException("Состав архива отличается от app-files.json.");
    }

    public PackageInventory CheckWindowsTarget(string install, PackageInventory old)
    {
        var present = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in old.Files.Keys.Union(Files.Keys, StringComparer.OrdinalIgnoreCase).Append(FileName))
        {
            string path = install;
            foreach (string part in name.Split('/').Prepend(""))
            {
                path = Path.Combine(path, part);
                if (File.Exists(path) || Directory.Exists(path))
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Точка повторной обработки в каталоге установки: " + path);
            }
            if (name == FileName) continue;
            if (old.Files.TryGetValue(name, out string hash))
            {
                if (name != "LimitsXplat.exe" && !Path.Exists(path)) continue;
                VerifyFile(path, hash);
                present.Add(name, hash);
            }
            else if (File.Exists(path) || Directory.Exists(path))
                throw new IOException("Путь занят посторонним файлом: " + path);
        }
        return new(old.Version, present);
    }
}
