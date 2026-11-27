using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using Microsoft.Win32;

namespace HFFVR.Patcher;

internal static class Program
{
    private const string DefaultGameDir = @"E:\SteamLibrary\steamapps\common\Human Fall Flat";
    private const string DefaultSteamVRWin32Dll = @"D:\steam\steamapps\common\SteamVR\bin\win32\openvr_api.dll";
    private const string DefaultVdxrJson32 = @"C:\Program Files\Virtual Desktop Streamer\OpenXR\virtualdesktop-openxr-32.json";

    // Exact Unity 2017.4.13f1 x86 UnityPlayer.dll GetD3D11Flags sequence around "force-d3d11-no-singlethreaded":
    //   6A 15                push 0x15
    //   B8 [01|00] 00 00 00  mov eax, 1 (D3D11_CREATE_DEVICE_SINGLETHREADED) -> patched to 0
    //   C7 45 E4 00 00 00 00 mov dword ptr [ebp-0x1C], 0
    //   84 DB                test bl, bl
    //   C7 45 F8 00 00 00 00 mov dword ptr [ebp-0x08], 0
    //   68 C0 9D EB 10       push "force-d3d11-nothreads"
    //   8D 4D E4             lea ecx, [ebp-0x1C]
    //   C7 45 FC 44 00 00 00 mov dword ptr [ebp-0x04], 0x44
    //   0F 45 F0             cmovne esi, eax
    private static readonly byte[] UnityPlayerD3D11OrigSig =
    {
        0x6A, 0x15, 0xB8, 0x01, 0x00, 0x00, 0x00,
        0xC7, 0x45, 0xE4, 0x00, 0x00, 0x00, 0x00,
        0x84, 0xDB,
        0xC7, 0x45, 0xF8, 0x00, 0x00, 0x00, 0x00,
        0x68, 0xC0, 0x9D, 0xEB, 0x10,
        0x8D, 0x4D, 0xE4,
        0xC7, 0x45, 0xFC, 0x44, 0x00, 0x00, 0x00,
        0x0F, 0x45, 0xF0
    };

    private static readonly byte[] UnityPlayerD3D11PatchedSig =
    {
        0x6A, 0x15, 0xB8, 0x00, 0x00, 0x00, 0x00,
        0xC7, 0x45, 0xE4, 0x00, 0x00, 0x00, 0x00,
        0x84, 0xDB,
        0xC7, 0x45, 0xF8, 0x00, 0x00, 0x00, 0x00,
        0x68, 0xC0, 0x9D, 0xEB, 0x10,
        0x8D, 0x4D, 0xE4,
        0xC7, 0x45, 0xFC, 0x44, 0x00, 0x00, 0x00,
        0x0F, 0x45, 0xF0
    };

    private static int Main(string[] args)
    {
        bool inspectOnly = args.Contains("--inspect", StringComparer.OrdinalIgnoreCase);
        bool restore = args.Contains("--restore", StringComparer.OrdinalIgnoreCase);

        string gameDir = GetArgValue(args, "--game")
            ?? Environment.GetEnvironmentVariable("HFF_GAME_DIR")
            ?? DefaultGameDir;

        string dataDir = Path.Combine(gameDir, "Human_Data");
        string ggmPath = Path.Combine(dataDir, "globalgamemanagers");
        string ggmBakPath = ggmPath + ".bak";
        string unityPlayerPath = Path.Combine(gameDir, "UnityPlayer.dll");
        string unityPlayerBakPath = unityPlayerPath + ".bak";
        string pluginsDir = Path.Combine(dataDir, "Plugins");
        string openvrDst = Path.Combine(pluginsDir, "openvr_api.dll");
        string legacyVdxrDir = Path.Combine(pluginsDir, "VDXR");
        string ocIniDst = Path.Combine(gameDir, "opencomposite.ini");

        string openvrSrc = GetArgValue(args, "--openvr")
            ?? Environment.GetEnvironmentVariable("HFF_OPENVR_DLL")
            ?? FindWin32OpenVrDll(openvrDst)
            ?? DefaultSteamVRWin32Dll;

        if (!Directory.Exists(gameDir))
        {
            Console.Error.WriteLine($"[ERROR] Game directory not found: {gameDir}");
            return 1;
        }

        if (!File.Exists(ggmPath))
        {
            Console.Error.WriteLine($"[ERROR] globalgamemanagers not found: {ggmPath}");
            return 1;
        }

        if (restore)
        {
            return Restore(ggmPath, ggmBakPath, unityPlayerPath, unityPlayerBakPath, openvrDst, ocIniDst, legacyVdxrDir);
        }

        string tpkPath = Path.Combine(AppContext.BaseDirectory, "classdata.tpk");
        if (!File.Exists(tpkPath))
        {
            Console.Error.WriteLine($"[ERROR] classdata.tpk not found: {tpkPath}");
            return 1;
        }

        if (inspectOnly)
        {
            return Inspect(ggmPath, unityPlayerPath, tpkPath, openvrDst, ocIniDst);
        }

        return Patch(ggmPath, ggmBakPath, unityPlayerPath, unityPlayerBakPath, tpkPath, openvrSrc, openvrDst, ocIniDst);
    }

    private static int Inspect(string ggmPath, string unityPlayerPath, string tpkPath, string openvrDst, string ocIniDst)
    {
        var manager = new AssetsManager();
        try
        {
            manager.LoadClassPackage(tpkPath);
            var ggmInst = manager.LoadAssetsFile(ggmPath, false);
            string unityVer = ggmInst.file.Metadata.UnityVersion;
            manager.LoadClassDatabaseFromPackage(unityVer);

            Console.WriteLine($"UnityVersion: {unityVer}");
            var buildSettingsInfos = ggmInst.file.GetAssetsOfType(AssetClassID.BuildSettings);
            Console.WriteLine($"BuildSettings count: {buildSettingsInfos.Count}");

            foreach (var info in buildSettingsInfos)
            {
                var baseField = manager.GetBaseField(ggmInst, info);
                Console.WriteLine($"BuildSettings PathID={info.PathId}");
                foreach (var child in baseField.Children)
                {
                    if (child.FieldName == "enabledVRDevices")
                    {
                        var arr = child["Array"];
                        Console.WriteLine($"  enabledVRDevices ({arr.Children.Count}):");
                        for (int i = 0; i < arr.Children.Count; i++)
                        {
                            Console.WriteLine($"    [{i}] {arr.Children[i].AsString}");
                        }
                    }
                    else if (child.FieldName == "hasPROVersion" || child.FieldName == "isNoWatermarkBuild" || child.FieldName == "m_BSVersion")
                    {
                        Console.WriteLine($"  {child.FieldName} = {child.AsString}");
                    }
                }
            }

            Console.WriteLine($"Plugins/openvr_api.dll exists: {File.Exists(openvrDst)}");
            Console.WriteLine($"opencomposite.ini (game root compat config) exists: {File.Exists(ocIniDst)}");
            if (File.Exists(ocIniDst))
            {
                string? invertLine = File.ReadAllLines(ocIniDst)
                    .Select(l => l.Trim())
                    .FirstOrDefault(l => l.StartsWith("invertUsingShaders", StringComparison.OrdinalIgnoreCase));
                Console.WriteLine($"  opencomposite.ini invertUsingShaders: {invertLine ?? "<missing>"}");
            }
            Console.WriteLine($"UnityPlayer.dll exists: {File.Exists(unityPlayerPath)}");
            if (File.Exists(unityPlayerPath))
            {
                Console.WriteLine($"  UnityPlayer.dll D3D11 multithread patch: {DescribeUnityPlayerD3D11Status(unityPlayerPath)}");
            }
            PrintRuntimeEnvironmentStatus();
            return 0;
        }
        finally
        {
            manager.UnloadAll(true);
        }
    }

    private static int Patch(
        string ggmPath,
        string ggmBakPath,
        string unityPlayerPath,
        string unityPlayerBakPath,
        string tpkPath,
        string openvrSrc,
        string openvrDst,
        string ocIniDst)
    {
        if (!File.Exists(ggmBakPath))
        {
            File.Copy(ggmPath, ggmBakPath, overwrite: false);
            Console.WriteLine($"[OK] Created backup: {ggmBakPath}");
        }
        else
        {
            Console.WriteLine($"[INFO] Backup already exists: {ggmBakPath}");
        }

        bool modified = false;
        string tmpPath = ggmPath + ".tmp";

        var manager = new AssetsManager();
        try
        {
            manager.LoadClassPackage(tpkPath);
            var ggmInst = manager.LoadAssetsFile(ggmPath, false);
            string unityVer = ggmInst.file.Metadata.UnityVersion;
            manager.LoadClassDatabaseFromPackage(unityVer);

            var buildSettingsInfos = ggmInst.file.GetAssetsOfType(AssetClassID.BuildSettings);
            if (buildSettingsInfos.Count == 0)
            {
                Console.Error.WriteLine("[ERROR] No BuildSettings asset found in globalgamemanagers.");
                return 1;
            }

            foreach (var info in buildSettingsInfos)
            {
                var baseField = manager.GetBaseField(ggmInst, info);
                var arrayField = baseField["enabledVRDevices"]["Array"];

                var existing = new List<string>();
                foreach (var item in arrayField.Children)
                {
                    existing.Add(item.AsString);
                }

                Console.WriteLine($"[INFO] Current enabledVRDevices: [{string.Join(", ", existing)}]");

                var desired = new List<string> { "None", "OpenVR" };
                foreach (string dev in existing)
                {
                    if (!string.Equals(dev, "None", StringComparison.Ordinal) &&
                        !string.Equals(dev, "OpenVR", StringComparison.Ordinal) &&
                        !desired.Contains(dev, StringComparer.Ordinal))
                    {
                        desired.Add(dev);
                    }
                }

                bool alreadyOrdered = existing.Count == desired.Count;
                if (alreadyOrdered)
                {
                    for (int i = 0; i < desired.Count; i++)
                    {
                        if (!string.Equals(existing[i], desired[i], StringComparison.Ordinal))
                        {
                            alreadyOrdered = false;
                            break;
                        }
                    }
                }

                if (!alreadyOrdered)
                {
                    arrayField.Children.Clear();
                    foreach (string dev in desired)
                    {
                        var devField = ValueBuilder.DefaultValueFieldFromArrayTemplate(arrayField);
                        devField.AsString = dev;
                        arrayField.Children.Add(devField);
                    }

                    info.SetNewData(baseField);
                    modified = true;
                }
            }

            if (modified)
            {
                using (var writer = new AssetsFileWriter(tmpPath))
                {
                    ggmInst.file.Write(writer);
                }
            }
        }
        finally
        {
            manager.UnloadAll(true);
        }

        if (modified)
        {
            File.Delete(ggmPath);
            File.Move(tmpPath, ggmPath);
            Console.WriteLine("[OK] Patched globalgamemanagers with enabledVRDevices = [\"None\", \"OpenVR\"].");
        }
        else
        {
            if (File.Exists(tmpPath)) File.Delete(tmpPath);
            Console.WriteLine("[OK] globalgamemanagers already has \"None\" and \"OpenVR\" enabled.");
        }

        if (!File.Exists(openvrSrc))
        {
            Console.Error.WriteLine($"[WARN] 32-bit openvr_api.dll not found at: {openvrSrc}");
            Console.Error.WriteLine("       Please pass --openvr <path-to-win32-openvr_api.dll>.");
            return 2;
        }

        if (!IsWin32Pe(openvrSrc))
        {
            Console.Error.WriteLine($"[ERROR] {openvrSrc} is NOT a 32-bit (x86) DLL! Human.exe requires x86 openvr_api.dll.");
            return 1;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(openvrDst)!);
        if (!string.Equals(Path.GetFullPath(openvrSrc), Path.GetFullPath(openvrDst), StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(openvrSrc, openvrDst, overwrite: true);
            Console.WriteLine($"[OK] Copied x86 openvr_api.dll -> {openvrDst}");
        }
        else
        {
            Console.WriteLine($"[OK] x86 openvr_api.dll already in place: {openvrDst}");
        }

        WriteDefaultOpenCompositeIni(ocIniDst);
        int upResult = PatchUnityPlayerD3D11Multithread(unityPlayerPath, unityPlayerBakPath);
        if (upResult != 0)
        {
            return upResult;
        }
        PrintRuntimeEnvironmentStatus();
        return 0;
    }

    private static string DescribeUnityPlayerD3D11Status(string unityPlayerPath)
    {
        byte[] data = File.ReadAllBytes(unityPlayerPath);
        List<int> origMatches = FindPatternOffsets(data, UnityPlayerD3D11OrigSig);
        List<int> patchedMatches = FindPatternOffsets(data, UnityPlayerD3D11PatchedSig);

        if (patchedMatches.Count == 1 && origMatches.Count == 0)
        {
            return $"PATCHED (file offset 0x{patchedMatches[0] + 3:X6})";
        }
        if (origMatches.Count == 1 && patchedMatches.Count == 0)
        {
            return $"UNPATCHED (file offset 0x{origMatches[0] + 3:X6})";
        }
        return $"UNEXPECTED (origMatches={origMatches.Count}, patchedMatches={patchedMatches.Count})";
    }

    private static int PatchUnityPlayerD3D11Multithread(string unityPlayerPath, string unityPlayerBakPath)
    {
        if (!File.Exists(unityPlayerPath))
        {
            Console.Error.WriteLine($"[ERROR] UnityPlayer.dll not found: {unityPlayerPath}");
            return 1;
        }

        byte[] data = File.ReadAllBytes(unityPlayerPath);
        List<int> origMatches = FindPatternOffsets(data, UnityPlayerD3D11OrigSig);
        List<int> patchedMatches = FindPatternOffsets(data, UnityPlayerD3D11PatchedSig);

        if (patchedMatches.Count == 1 && origMatches.Count == 0)
        {
            Console.WriteLine($"[OK] UnityPlayer.dll already patched for D3D11 multithreading (0x{patchedMatches[0] + 3:X6}).");
            return 0;
        }

        if (origMatches.Count != 1 || patchedMatches.Count != 0)
        {
            Console.Error.WriteLine(
                $"[ERROR] Could not uniquely locate UnityPlayer.dll GetD3D11Flags signature " +
                $"(origMatches={origMatches.Count}, patchedMatches={patchedMatches.Count}). Refusing to patch.");
            return 4;
        }

        if (!File.Exists(unityPlayerBakPath))
        {
            File.Copy(unityPlayerPath, unityPlayerBakPath, overwrite: false);
            Console.WriteLine($"[OK] Created backup: {unityPlayerBakPath}");
        }
        else
        {
            Console.WriteLine($"[INFO] Backup already exists: {unityPlayerBakPath}");
        }

        int patchOffset = origMatches[0] + 3; // immediate operand of 'mov eax, 1' -> 'mov eax, 0'
        data[patchOffset] = 0x00;

        string tmpPath = unityPlayerPath + ".tmp";
        File.WriteAllBytes(tmpPath, data);
        File.Delete(unityPlayerPath);
        File.Move(tmpPath, unityPlayerPath);
        Console.WriteLine($"[OK] Patched UnityPlayer.dll at 0x{patchOffset:X6} (cleared default D3D11_CREATE_DEVICE_SINGLETHREADED flag).");
        return 0;
    }

    private static List<int> FindPatternOffsets(byte[] haystack, byte[] needle)
    {
        var matches = new List<int>();
        if (needle.Length == 0 || haystack.Length < needle.Length)
        {
            return matches;
        }

        byte first = needle[0];
        int limit = haystack.Length - needle.Length;
        for (int i = 0; i <= limit; i++)
        {
            if (haystack[i] != first)
            {
                continue;
            }

            bool ok = true;
            for (int j = 1; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    ok = false;
                    break;
                }
            }

            if (ok)
            {
                matches.Add(i);
            }
        }
        return matches;
    }

    private static void WriteDefaultOpenCompositeIni(string ocIniDst)
    {
        if (File.Exists(ocIniDst))
        {
            string[] lines = File.ReadAllLines(ocIniDst);
            bool foundInvert = false;
            bool updated = false;
            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                int eq = trimmed.IndexOf('=');
                if (eq > 0 && trimmed.Substring(0, eq).Trim().Equals("invertUsingShaders", StringComparison.OrdinalIgnoreCase))
                {
                    foundInvert = true;
                    string val = trimmed.Substring(eq + 1).Trim();
                    if (!val.Equals("true", StringComparison.OrdinalIgnoreCase) && val != "1")
                    {
                        lines[i] = "invertUsingShaders=true";
                        updated = true;
                    }
                }
            }

            if (!foundInvert)
            {
                lines = lines.Append("invertUsingShaders=true").ToArray();
                updated = true;
            }

            if (updated)
            {
                File.WriteAllText(ocIniDst, string.Join(Environment.NewLine, lines) + Environment.NewLine);
                Console.WriteLine($"[OK] Updated opencomposite.ini (invertUsingShaders=true) -> {ocIniDst}");
            }
            else
            {
                Console.WriteLine($"[INFO] opencomposite.ini already configured (invertUsingShaders=true): {ocIniDst}");
            }
            return;
        }

        string content = string.Join(Environment.NewLine, new[]
        {
            "; HFFVR compatibility defaults when running under OpenComposite + OpenXR (VDXR)",
            "renderCustomHands=false",
            "supersampleRatio=1.0",
            "invertUsingShaders=true",
            "enableHiddenMeshFix=true",
            "admitUnknownProps=true",
            "haptics=true",
            "stopOnSoftAbort=false",
            string.Empty
        });
        File.WriteAllText(ocIniDst, content);
        Console.WriteLine($"[OK] Created OpenComposite compatibility config -> {ocIniDst}");
    }

    private static int Restore(
        string ggmPath,
        string ggmBakPath,
        string unityPlayerPath,
        string unityPlayerBakPath,
        string openvrDst,
        string ocIniDst,
        string legacyVdxrDir)
    {
        if (File.Exists(ggmBakPath))
        {
            File.Copy(ggmBakPath, ggmPath, overwrite: true);
            Console.WriteLine($"[OK] Restored {ggmPath} from backup.");
        }
        else
        {
            Console.WriteLine("[INFO] No backup file found; globalgamemanagers left untouched.");
        }

        if (File.Exists(unityPlayerBakPath))
        {
            File.Copy(unityPlayerBakPath, unityPlayerPath, overwrite: true);
            Console.WriteLine($"[OK] Restored {unityPlayerPath} from backup.");
        }
        else
        {
            Console.WriteLine("[INFO] No UnityPlayer.dll backup found; UnityPlayer.dll left untouched.");
        }

        if (File.Exists(openvrDst))
        {
            File.Delete(openvrDst);
            Console.WriteLine($"[OK] Removed {openvrDst}");
        }

        if (File.Exists(ocIniDst))
        {
            File.Delete(ocIniDst);
            Console.WriteLine($"[OK] Removed {ocIniDst}");
        }

        if (Directory.Exists(legacyVdxrDir))
        {
            Directory.Delete(legacyVdxrDir, recursive: true);
            Console.WriteLine($"[OK] Removed legacy {legacyVdxrDir}");
        }

        return 0;
    }

    private static void PrintRuntimeEnvironmentStatus()
    {
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string vrpathFile = Path.Combine(localAppData, "openvr", "openvrpaths.vrpath");
            if (File.Exists(vrpathFile))
            {
                string json = File.ReadAllText(vrpathFile);
                Match runtimeArr = Regex.Match(json, @"""runtime""\s*:\s*\[(?<arr>[^\]]*)\]", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                if (runtimeArr.Success)
                {
                    var runtimes = Regex.Matches(runtimeArr.Groups["arr"].Value, @"""(?<val>(?:[^""\\]|\\.)*)""")
                        .Cast<Match>()
                        .Select(m => m.Groups["val"].Value.Replace(@"\\", @"\"))
                        .ToList();
                    Console.WriteLine($"System OpenVR runtime (openvrpaths.vrpath): [{string.Join(", ", runtimes)}]");
                }
            }
            else
            {
                Console.WriteLine($"System OpenVR runtime (openvrpaths.vrpath): <not found at {vrpathFile}>");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"System OpenVR runtime (openvrpaths.vrpath): <unavailable: {ex.Message}>");
        }

        string? vdxrJson = FindVdxrJson32();
        Console.WriteLine($"VDXR 32-bit manifest found: {(vdxrJson != null ? vdxrJson : "NOT FOUND")}");

#if NET5_0_OR_GREATER
        if (OperatingSystem.IsWindows())
#else
        if (Environment.OSVersion.Platform == PlatformID.Win32NT)
#endif
        {
            try
            {
                using RegistryKey hklm32 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
                using RegistryKey? oxrKey = hklm32.OpenSubKey(@"SOFTWARE\Khronos\OpenXR\1");
                string? active32 = oxrKey?.GetValue("ActiveRuntime") as string;
                Console.WriteLine($"System 32-bit OpenXR ActiveRuntime: {active32 ?? "<unset>"}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"System 32-bit OpenXR ActiveRuntime: <unavailable: {ex.Message}>");
            }
        }
    }

    private static string? GetArgValue(string[] args, string key)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], key, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }
        return null;
    }

    private static string? FindWin32OpenVrDll(string existingDst)
    {
        string[] candidates =
        {
            Path.Combine(AppContext.BaseDirectory, "openvr_api.dll"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "resources", "openvr_api.dll")),
            DefaultSteamVRWin32Dll,
            @"C:\Program Files (x86)\Steam\steamapps\common\SteamVR\bin\win32\openvr_api.dll",
            @"E:\SteamLibrary\steamapps\common\SteamVR\bin\win32\openvr_api.dll",
            existingDst,
        };
        return candidates.FirstOrDefault(p => File.Exists(p) && IsWin32Pe(p));
    }

    private static string? FindVdxrJson32()
    {
        string programFiles64 = Environment.GetEnvironmentVariable("ProgramW6432")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        string[] candidates =
        {
            DefaultVdxrJson32,
            Path.Combine(programFiles64, "Virtual Desktop Streamer", "OpenXR", "virtualdesktop-openxr-32.json"),
        };

        string? found = candidates.FirstOrDefault(File.Exists);
        if (found != null) return found;

#if NET5_0_OR_GREATER
        if (OperatingSystem.IsWindows())
#else
        if (Environment.OSVersion.Platform == PlatformID.Win32NT)
#endif
        {
            try
            {
                foreach (var proc in Process.GetProcessesByName("VirtualDesktop.Streamer"))
                {
                    try
                    {
                        string? exe = proc.MainModule?.FileName;
                        if (exe != null && exe.Length > 0)
                        {
                            string candidate = Path.Combine(Path.GetDirectoryName(exe)!, "OpenXR", "virtualdesktop-openxr-32.json");
                            if (File.Exists(candidate)) return candidate;
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        proc.Dispose();
                    }
                }
            }
            catch
            {
            }

            foreach (RegistryView view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
            {
                try
                {
                    using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using RegistryKey? openXrKey = hklm.OpenSubKey(@"SOFTWARE\Khronos\OpenXR\1");
                    string? active = openXrKey?.GetValue("ActiveRuntime") as string;
                    if (active != null && active.Length > 0)
                    {
                        if (active.IndexOf("virtualdesktop-openxr-32.json", StringComparison.OrdinalIgnoreCase) >= 0 &&
                            File.Exists(active))
                        {
                            return active;
                        }

                        string sibling32 = Path.Combine(Path.GetDirectoryName(active) ?? string.Empty, "virtualdesktop-openxr-32.json");
                        if (File.Exists(sibling32))
                        {
                            return sibling32;
                        }
                    }

                    using RegistryKey? availKey = hklm.OpenSubKey(@"SOFTWARE\Khronos\OpenXR\1\AvailableRuntimes");
                    if (availKey != null)
                    {
                        foreach (string valueName in availKey.GetValueNames())
                        {
                            if (valueName.IndexOf("virtualdesktop-openxr-32.json", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                File.Exists(valueName))
                            {
                                return valueName;
                            }
                        }
                    }

                    using RegistryKey? svcKey = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Virtual Desktop Service");
                    string? imagePath = svcKey?.GetValue("ImagePath") as string;
                    if (imagePath != null && imagePath.Length > 0)
                    {
                        string trimmed = imagePath.Trim().Trim('"');
                        string? dir = Path.GetDirectoryName(trimmed);
                        if (dir != null && dir.Length > 0)
                        {
                            string candidate = Path.Combine(dir, "OpenXR", "virtualdesktop-openxr-32.json");
                            if (File.Exists(candidate))
                            {
                                return candidate;
                            }
                        }
                    }
                }
                catch
                {
                }
            }
        }

        return null;
    }

    private static bool IsWin32Pe(string path)
    {
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs);
        if (fs.Length < 0x40) return false;
        fs.Position = 0x3C;
        int peOffset = br.ReadInt32();
        if (peOffset < 0 || peOffset + 6 > fs.Length) return false;
        fs.Position = peOffset + 4;
        ushort machine = br.ReadUInt16();
        return machine == 0x014C;
    }
}
