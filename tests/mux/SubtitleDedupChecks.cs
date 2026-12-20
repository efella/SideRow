using WatchTogether.Desktop;
using static DependencyChecks;

internal static class SubtitleDedupChecks
{
    internal static async Task Run(string root,ToolPair tools,bool trash)
    {
        EmbeddedSubtitleRegistry.Root=Path.Combine(root,"registry");
        var dir=Directory.CreateDirectory(Path.Combine(root,"subs-test")).FullName;
        EpisodeEmbedQueue.DirectoryPath=Path.Combine(root,"leases");
        var source=Path.Combine(dir,"Show.S01E01.mkv");
        var sub=Path.ChangeExtension(source,"tur.srt");
        File.Copy(Directory.GetFiles(root,"*S01E01.mkv").First(),source);
        File.Copy(Directory.GetFiles(root,"*.srt").First(),sub);
        var mux=new MuxCoordinator(tools);
        var job=await mux.Open(source,default);
        await mux.Add(job,new(sub,"tur",false,false),default);
        var added=EmbeddedSubtitleRegistry.Added(job);
        var options=new AppPreferences{EmbedBeforeSend=true};
        string path;
        using(var queue=new EpisodeEmbedQueue())
        {
            path=await queue.Prepare(source,[sub],options,Task.FromResult<ToolPair?>(tools),(_,_)=>throw new Exception(),(_,_)=>{});
            Require(MediaReplacement.Staging(path) && (await mux.Open(path,default)).Tracks.Last().Language=="tur","Temporary embed");
            Require(Sidecar.Find(source).Length==1,"Temporary embed must not suppress");
            queue.SetConsumers(["alex","kai","derya"]);
            queue.ReleaseConsumer("kai");queue.ReleaseConsumer("kai");queue.ReleaseConsumer("alex");
            EpisodeEmbedQueue.RecoverUploads();
            Require(File.Exists(path),"Active shared copy was removed");
            queue.ReleaseConsumer("derya");
            Require(!File.Exists(path),"Final release leaked a shared copy");
        }
        Require(!File.Exists(path),"Temporary copy leaked");
        var orphan=Path.Combine(dir,$".subbs-{Guid.NewGuid():N}.mkv");
        File.Copy(source,orphan);
        var lease=Path.Combine(EpisodeEmbedQueue.DirectoryPath,Path.GetFileNameWithoutExtension(orphan)+".lease");
        using(var writer=new BinaryWriter(File.Create(lease))) {writer.Write(orphan);writer.Write(PlatformFiles.Identity(orphan));}
        EpisodeEmbedQueue.RecoverUploads();
        Require(!File.Exists(orphan) && !File.Exists(lease),"Startup cleanup");
        EmbeddedSubtitleRegistry.Commit(source,[],added,0,_=>false);
        Require(File.Exists(sub) && Sidecar.Find(source).Length==0 && EmbeddedSubtitleRegistry.Added(job).Length==0,"Keep");
        Require((await mux.Scan(dir,default)).Single().Subtitles.Length==0,"Batch duplicate");
        File.AppendAllText(sub,"\n");
        Require(Sidecar.Find(source).Length==1,"Modified sidecar");
        added=EmbeddedSubtitleRegistry.Added(job);
        var other=Path.ChangeExtension(source,"mp4");
        File.Copy(source,other);
        EmbeddedSubtitleRegistry.Commit(source,[],added,2,_=>false);
        Require(File.Exists(sub),"Shared sidecar removed");
        File.Delete(other);
        EmbeddedSubtitleRegistry.Commit(source,[],added,2,_=>false);
        Require(File.Exists(Path.Combine(dir,"_original_subs",Path.GetFileName(sub))),"Archive");
        if(trash)
        {
            File.Copy(Path.Combine(dir,"_original_subs",Path.GetFileName(sub)),sub);
            EmbeddedSubtitleRegistry.Commit(source,[],added,1,_=>false);
            Require(!File.Exists(sub) && File.Exists(source),"Trash cleanup");
            Console.WriteLine("Trash cleanup passed");
        }
        Console.WriteLine("Temporary embed, deduplication, changed and shared subtitles, archive passed");
    }
}
