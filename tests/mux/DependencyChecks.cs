using System.IO.Compression;
using WatchTogether.Desktop;

static class DependencyChecks
{
    internal static void Require(bool ok,string message)
    {
        if(!ok) throw new Exception(message);
    }

    sealed class CancelDownload(CancellationTokenSource cts):IProgress<(double,string)>
    {
        public void Report((double,string) progress)
        {
            // Fast downloads can finish before the first throttled speed update.
            // The next positive progress report precedes extraction.
            if(progress.Item1 > 0 || progress.Item2.Contains("MiB/s")) cts.Cancel();
        }
    }

    static void CheckMachO(string path)
    {
        // A universal image with one embedded arm64 MH_EXECUTE header at offset 64.
        byte[] image=new byte[96];
        Convert.FromHexString("CAFEBABE000000010100000C00000000000000400000002000000006").CopyTo(image,0);
        Convert.FromHexString("CFFAEDFE0C0000010000000002000000").CopyTo(image,64);
        foreach(var bytes in new[] { image, image[64..] })
        {
            File.WriteAllBytes(path,bytes);
            ToolPlatform.RequireArm64(path);
            bytes[^28]=7; // Intel CPU in the thin image or mislabeled ARM64 slice.
            File.WriteAllBytes(path,bytes);
            try { ToolPlatform.RequireArm64(path); throw new Exception("Accepted Intel slice"); }
            catch(InvalidDataException) {}
        }
    }

    static async Task Main(string[] args)
    {
        var root=Directory.CreateTempSubdirectory("mux-checks-");
        try
        {
            var pair=await DependencyManager.Discover(null);
            var active=Guid.NewGuid().ToString("N");
            File.WriteAllText(Path.Combine(root.FullName,"active"),active);
            var managed=Path.Combine(root.FullName,active);
            var candidates=DependencyManager.Candidates("override",root.FullName,"bundle",["path"]);
            string[] expected=OperatingSystem.IsMacOS()
                ? ["override",managed,"bundle","/opt/homebrew/bin","/usr/local/bin","/opt/local/bin",
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".local","bin"),"path"]
                : ["override",managed,root.FullName,"bundle","path"];
            Require(candidates.SequenceEqual(expected),"Search order");
            var a=root.CreateSubdirectory("a").FullName;
            var b=root.CreateSubdirectory("b").FullName;
            CheckMachO(Path.Combine(a,"universal"));
            File.WriteAllText(ToolPlatform.Encoder(a),"");
            File.WriteAllText(ToolPlatform.Probe(b),"");
            Require(await DependencyManager.Find([a,b])==null,"Mixed pairs");
            var sum=new string('a',64);
            var line=sum+"  "+DependencyInstaller.ZipName;
            Require(DependencyInstaller.Checksum(line,DependencyInstaller.ZipName)==sum.ToUpperInvariant(),"SHA");
            foreach(var bad in new[]{line+".bak",line+"\n"+line,"bad"})
            {
                try { DependencyInstaller.Checksum(bad,DependencyInstaller.ZipName); throw new Exception("Unsafe checksum"); }
                catch(InvalidDataException) {}
            }
            var zip=Path.Combine(a,"bad.zip");
            using(var z=ZipFile.Open(zip,ZipArchiveMode.Create))
            using(var entry=z.CreateEntry("../bin/"+Path.GetFileName(ToolPlatform.Encoder(a))).Open())
                entry.WriteByte(1);
            try
            {
                if(OperatingSystem.IsMacOS()) await DependencyInstaller.ExtractMac(zip,b,"ffmpeg",default);
                else await DependencyInstaller.Extract(zip,b,default);
                throw new Exception("Accepted traversal");
            }
            catch(InvalidDataException) {}
            if(args.Contains("--live"))
            {
                pair=await DependencyInstaller.Install(root.FullName,new Progress<(double,string)>(p=>Console.WriteLine(p.Item2)),default);
                if(OperatingSystem.IsWindows()) Require(!pair.BurnIn,"LGPL build");
                Require(await DependencyManager.Find(candidates)==pair,"Managed activation");
                using var stop=new CancellationTokenSource();
                try
                {
                    await DependencyInstaller.Install(root.FullName,new CancelDownload(stop),stop.Token);
                    throw new Exception("Download did not cancel");
                }
                catch(OperationCanceledException) when(stop.IsCancellationRequested) {}
                Require(!root.EnumerateDirectories(".install-*").Any() && await DependencyManager.Find(candidates)==pair,"Cancelled install changed active pair");
                Console.WriteLine("Live installation and cancellation passed");
            }
            if(pair==null) throw new Exception("Install FFmpeg or run with --live to test a temporary installation.");
            Console.WriteLine($"Dependency checks passed with {pair.Version} burn={pair.BurnIn}");
            EpisodeEmbedQueue.DirectoryPath=Path.Combine(root.FullName,"leases");
            EmbeddedSubtitleRegistry.Root=Path.Combine(root.FullName,"registry");
            await SubbsProtocolChecks.Run(root.FullName,pair);
            await ReplacementChecks.Run(root.FullName,pair);
            await SubtitleDedupChecks.Run(root.FullName,pair,args.Contains("--trash"));
        }
        finally {root.Delete(true);}
    }
}

namespace WatchTogether.Desktop
{
    internal static partial class DependencyInstaller
    {
        // The workflow fetches this public API response once with gh. No token
        // reaches the test process, downloaded tools or release binaries.
        static partial void UseTestRelease(ref byte[]? metadata)
        {
            if (Environment.GetCommandLineArgs().Contains("--ci"))
                metadata = File.ReadAllBytes("artifacts/ffmpeg-release.json");
        }
    }
}
