using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace Pcl2Patch;

/// <summary>对目标文件的基本描述。</summary>
public sealed class FileSnapshot
{
    public string Path;
    public long Size;
    public string Sha256;
    public string AssemblyName;
    public string Version;
    public string Mvid;
    public string Kind;

    public string OneLine =>
        $"{AssemblyName} {Version} · {Size / 1024.0 / 1024.0:F1} MB · {Mvid}";
}

/// <summary>一次补丁运行的完整结果。</summary>
public sealed class PatchRun
{
    public FileSnapshot Snapshot;
    public List<PatchOutcome> Probe = new();
    public List<PatchOutcome> Applied = new();
    public List<PatchOutcome> Verified = new();

    public bool Success;
    public bool NothingToDo;
    public string TargetPath;
    public string BackupPath;
    public string Message;
}

/// <summary>
/// CLI 和 GUI 共用的补丁流程：
/// 副本上工作 -> 探测 -> 应用 -> 写入暂存文件 -> 回读自检 -> 备份 -> 替换。
/// 任何一步失败都不会写坏原文件。
/// </summary>
public static class Patcher
{
    static T ReadTarget<T>(string path, Func<FileStream, Ctx, T> managed,
        Func<byte[], CePatcher.Target, T> bundled, bool allowUnknown = false)
    {
        using var file = File.OpenRead(path);
        Ctx ctx;
        try
        {
            ctx = Ctx.Open(path, file);
        }
        catch (Exception)
        {
            file.Position = 0;
            if (file.Length > int.MaxValue) throw new IOException("文件过大，无法读取为单个字节数组。");
            using var reader = new BinaryReader(file);
            var data = reader.ReadBytes((int)file.Length);
            if (CePatcher.TryOpen(data, out var ce)) return bundled(data, ce);
            if (allowUnknown) return default;
            throw;
        }
        using (ctx) return managed(file, ctx);
    }

    static FileSnapshot ManagedSnapshot(string path, FileStream input, Ctx c)
    {
        var position = input.Position;
        input.Position = 0;
        var hash = Hash(input);
        input.Position = position;
        return new FileSnapshot
        {
            Path = path, Size = input.Length, Sha256 = hash,
            AssemblyName = c.Asm.Name.Name, Version = c.Asm.Name.Version.ToString(),
            Mvid = c.Mod.Mvid.ToString(), Kind = c.Mod.Kind.ToString(),
        };
    }

    static FileSnapshot CeSnapshot(string path, byte[] data, CePatcher.Target ce)
    {
        using var input = new MemoryStream(data);
        return new FileSnapshot
        {
            Path = path, Size = data.Length, Sha256 = Hash(input),
            AssemblyName = "Plain Craft Launcher 2", Version = ce.Version,
            Mvid = "PCL-CE", Kind = "CE 单文件",
        };
    }

    public static FileSnapshot Inspect(string path) => ReadTarget(path,
        (file, c) => ManagedSnapshot(path, file, c), (data, ce) => CeSnapshot(path, data, ce));

    static (byte[] Data, CePatcher.Target Target) ReadCe(string path) =>
        ReadTarget<(byte[], CePatcher.Target)>(path, (_, _) => default, (data, ce) => (data, ce), allowUnknown: true);

    public static bool IsCe(string path) => ReadCe(path).Target != null;

    public static List<PatchOutcome> Probe(string path, PatchOptions options) => Probe(path, options, null);

    public static List<PatchOutcome> Probe(string path, PatchOptions options, Action<FileSnapshot> inspected) =>
        ReadTarget(path, (file, c) =>
        {
            inspected?.Invoke(ManagedSnapshot(path, file, c));
            return Patches.Run(c, options, dry: true).ToList();
        }, (data, ce) =>
        {
            inspected?.Invoke(CeSnapshot(path, data, ce));
            return new List<PatchOutcome> { CePatcher.Probe(data, ce) };
        });

    /// <summary>
    /// 打补丁。<paramref name="outputPath"/> 为 null 时原地写入（带备份）。
    /// </summary>
    public static PatchRun Run(string inputPath, string outputPath, PatchOptions options,
        bool backup, Action<string> log)
    {
        var run = new PatchRun { TargetPath = outputPath ?? inputPath };
        var backupInPlace = outputPath == null && backup;
        if (log == null) log = _ => { };

        var bundle = ReadCe(inputPath);
        if (bundle.Target != null)
            return RunCe(inputPath, bundle, run, backupInPlace, log);

        var work = Path.Combine(Path.GetTempPath(), "pcl2-patch-" + Guid.NewGuid().ToString("N") + ".exe");
        File.Copy(inputPath, work, true);

        try
        {
            using (var c = Ctx.Open(work))
            {
                using (var input = File.OpenRead(inputPath))
                    run.Snapshot = ManagedSnapshot(inputPath, input, c);

                log($"{run.Snapshot.AssemblyName} {run.Snapshot.Version}");
                log($"SHA256 {run.Snapshot.Sha256}");

                run.Probe = Patches.Run(c, options, dry: true).ToList();
                foreach (var o in run.Probe) log(Line(o));

                if (FinishIfUnchanged(run, log)) return run;

                if (run.Probe.Any(x => x.State == PatchState.Failed) && options.Strict)
                {
                    run.Message = "有补丁无法定位（--strict），未做任何修改。";
                    log(run.Message);
                    return run;
                }

                run.Applied = Patches.Run(c, options, dry: false).ToList();
                foreach (var o in run.Applied) log(Line(o));

                var staged = work + ".out";
                c.Write(staged);
                try { c.Mod.Dispose(); } catch { /* ignore */ }

                using (var v = Ctx.Open(staged))
                {
                    run.Verified = Patches.Run(v, options, dry: true).ToList();
                    var bad = run.Verified.Where(x => x.State == PatchState.Failed).ToList();
                    if (bad.Count > 0)
                    {
                        foreach (var o in bad) log(Line(o));
                        run.Message = "回读自检失败，已放弃写入。";
                        log(run.Message);
                        return run;
                    }
                }
                WriteVerifiedFile(staged, run, backupInPlace, log);
                try { File.Delete(staged); } catch { /* ignore */ }
                return FinishWrite(run, log);
            }
        }
        finally
        {
            try { File.Delete(work); } catch { /* ignore */ }
        }
    }

    /// <summary>PCL-CE 单文件包：等长原地改写，不需要重组 bundle。</summary>
    static PatchRun RunCe(string inputPath, (byte[] Data, CePatcher.Target Target) bundle,
        PatchRun run, bool backupInPlace, Action<string> log)
    {
        var (data, ce) = bundle;
        run.Snapshot = CeSnapshot(inputPath, data, ce);
        if (string.IsNullOrEmpty(run.Snapshot.Version)) run.Snapshot.Version = "?";
        log($"{run.Snapshot.AssemblyName} {run.Snapshot.Version} (PCL-CE)");
        log($"SHA256 {run.Snapshot.Sha256}");

        run.Probe = new List<PatchOutcome> { CePatcher.Probe(data, ce) };
        foreach (var o in run.Probe) log(Line(o));

        if (run.Probe.Any(x => x.State == PatchState.Failed))
        {
            run.Message = "补丁无法定位，未做任何修改。";
            log(run.Message);
            return run;
        }
        if (FinishIfUnchanged(run, log)) return run;

        byte[] patched;
        try
        {
            patched = CePatcher.Apply(data, ce, out var note);
            run.Applied = new List<PatchOutcome>
            {
                new PatchOutcome { Id = CePatcher.PatchId, Title = CePatcher.PatchTitle, State = PatchState.Applied, Detail = note },
            };
        }
        catch (PatchException ex)
        {
            run.Message = "写入前自检失败：" + ex.Message;
            log(run.Message);
            return run;
        }
        foreach (var o in run.Applied) log(Line(o));

        var staged = Path.Combine(Path.GetTempPath(), "pcl2-patch-ce-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            File.WriteAllBytes(staged, patched);

            var verifyData = File.ReadAllBytes(staged);
            if (!CePatcher.TryOpen(verifyData, out var verifiedTarget))
            {
                run.Message = "回读自检失败：单文件包无法解析。";
                log(run.Message);
                return run;
            }
            var verified = CePatcher.Probe(verifyData, verifiedTarget);
            run.Verified = new List<PatchOutcome> { verified };
            if (verified.State != PatchState.Already)
            {
                log(Line(verified));
                run.Message = "回读自检失败，已放弃写入。";
                log(run.Message);
                return run;
            }
            WriteVerifiedFile(staged, run, backupInPlace, log);
            return FinishWrite(run, log);
        }
        finally
        {
            try { File.Delete(staged); } catch { /* ignore */ }
        }
    }

    static bool FinishIfUnchanged(PatchRun run, Action<string> log)
    {
        if (!run.Probe.All(x => x.State is PatchState.Already or PatchState.Skipped)) return false;
        run.Success = true;
        run.NothingToDo = true;
        run.Message = "这个文件已经处理过，无需重复打补丁。";
        log(run.Message);
        return true;
    }

    static void WriteVerifiedFile(string staged, PatchRun run, bool backupInPlace, Action<string> log)
    {
        log("回读自检: 通过");
        if (backupInPlace)
        {
            run.BackupPath = run.TargetPath + ".bak";
            if (!File.Exists(run.BackupPath))
            {
                File.Copy(run.TargetPath, run.BackupPath);
                log("备份: " + run.BackupPath);
            }
        }
        File.Copy(staged, run.TargetPath, true);
    }

    static PatchRun FinishWrite(PatchRun run, Action<string> log)
    {
        run.Success = true;
        run.Message = "已写入: " + run.TargetPath;
        log(run.Message);
        return run;
    }

    public static string Line(PatchOutcome o)
    {
        var mark = o.State switch
        {
            PatchState.Applied => "[+]",
            PatchState.Already => "[=]",
            PatchState.Skipped => "[-]",
            _ => "[!]",
        };
        return $"{mark} {o.Title,-18} {o.Detail}";
    }

    public static string Hash(string path)
    {
        using var fs = File.OpenRead(path);
        return Hash(fs);
    }

    static string Hash(Stream input)
    {
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "");
    }
}
