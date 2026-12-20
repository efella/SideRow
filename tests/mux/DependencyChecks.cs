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
            if(progress.Item2.Contains("MiB/s")) cts.Cancel();
        }
    }

    static async Task Main(string[] args)
    {
        var root=Directory.CreateTempSubdirectory("mux-checks-");
        try
        {
            var pair=await DependencyManager.Discover(null) ?? throw new Exception("Test requires FFmpeg");
            Console.WriteLine($"Detected {pair.Version} burn={pair.BurnIn}");
            var candidates=DependencyManager.Candidates("override",root.FullName,"bundle",["path"]);
            Require(candidates.SequenceEqual(["override",root.FullName,"bundle","path"]),"Search order");
            var a=root.CreateSubdirectory("a").FullName;
            var b=root.CreateSubdirectory("b").FullName;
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
            using(var z=ZipFile.Open(zip,ZipArchiveMode.Create)) z.CreateEntry("../bin/ffmpeg.exe").Open().Dispose();
            try { await DependencyInstaller.Extract(zip,b,default); throw new Exception("Accepted traversal"); }
            catch(InvalidDataException) {}
            if(args.Contains("--live"))
            {
                pair=await DependencyInstaller.Install(root.FullName,new Progress<(double,string)>(p=>Console.WriteLine(p.Item2)),default);
                Require(!pair.BurnIn && await DependencyManager.Find(candidates)==pair,"LGPL activation");
                using var stop=new CancellationTokenSource();
                try
                {
                    await DependencyInstaller.Install(root.FullName,new CancelDownload(stop),stop.Token);
                    throw new Exception("Download did not cancel");
                }
                catch(OperationCanceledException) when(stop.IsCancellationRequested) {}
                Require(!root.EnumerateDirectories(".install-*").Any() && await DependencyManager.Find(candidates)==pair,"Cancelled install changed active pair");
                Console.WriteLine("Live LGPL installation and cancellation passed");
            }
            Console.WriteLine("Dependency checks passed");
            await SubbsProtocolChecks.Run(root.FullName,pair);
            await ReplacementChecks.Run(root.FullName,pair);
            await SubtitleDedupChecks.Run(root.FullName,pair);
        }
        finally {root.Delete(true);}
    }
}
