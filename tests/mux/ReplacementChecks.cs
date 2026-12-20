using WatchTogether.Desktop;
using static DependencyChecks;

internal static class ReplacementChecks
{
    internal static async Task Run(string root,ToolPair pair)
    {
        var mux=new MuxCoordinator(pair);
        var dir=Directory.CreateDirectory(Path.Combine(root,"replace")).FullName;
        var source=Path.Combine(dir,"clip.avi");
        File.Copy(Directory.GetFiles(root,"*.avi").First(),source);
        var target=Path.ChangeExtension(source,"mkv");
        var temp=MediaReplacement.TempName(source,"mkv");
        var backup=source+".subbs_bak";
        var job=await mux.Open(source,default);
        job.OutputPath=target;
        var id=PlatformFiles.Identity(source);
        var attrs=(File.GetAttributes(source) & ~FileAttributes.Normal)|FileAttributes.ReadOnly;
        File.SetAttributes(source,attrs);
        bool failedReleased=false,restored=false;
        var host=new MediaReplacement.Hooks(()=>{},()=>Task.CompletedTask,()=>Task.CompletedTask,()=>Task.FromResult<string?>(null),
            path=>{
                if(path==target) throw new IOException("Decoder failure");
                restored=true;
                return Task.CompletedTask;
            },()=>{failedReleased=true;return Task.CompletedTask;});
        using(var lease=ReplacementJournal.Reserve(dir,source))
        {
            try { using var other=ReplacementJournal.Reserve(dir,source);throw new Exception("Concurrent replacement"); }
            catch(IOException) {}
        }
        try {await MediaReplacement.Replace(mux,job,host,(_,_)=>{},default,dir);throw new Exception("Accepted failed decoder");}
        catch(IOException ex) when(ex.Message=="Decoder failure") {}
        Require(failedReleased && restored && PlatformFiles.Identity(source)==id && !File.Exists(target) && File.GetAttributes(source)==attrs,"Rollback");
        File.Copy(source,temp);
        var journal=new ReplacementJournal(source,target,temp,backup,id,PlatformFiles.Identity(temp),attrs);
        journal.Write(dir);
        PlatformFiles.Swap(journal);
        Require(ReplacementJournal.Recover(dir)==0 && PlatformFiles.Identity(source)==id && !File.Exists(target),"Crash rollback");
        File.Copy(source,temp);
        journal=journal with { OutputId=PlatformFiles.Identity(temp) };
        journal.Write(dir);
        PlatformFiles.Writable(source);
        File.Move(source,backup);
        Require(ReplacementJournal.Recover(dir)==0 && PlatformFiles.Identity(source)==id && !File.Exists(temp),"Interrupted container change");
        using var cts=new CancellationTokenSource();
        try {await MediaReplacement.Replace(mux,job,host,(p,_)=>cts.Cancel(),cts.Token,dir);throw new Exception("Cancellation");}
        catch(OperationCanceledException) {}
        Require(!File.Exists(temp) && PlatformFiles.Identity(source)==id,"Cancellation cleanup");
        using var locked=OperatingSystem.IsWindows() ? File.Open(source,FileMode.Open,FileAccess.Read,FileShare.Read) : null;
        int fallback=0,retries=0;
        var success=host with {Rebuild=()=>{fallback++;return Task.CompletedTask;},
            Locked=()=>{locked!.Dispose();retries++;return Task.FromResult<string?>("");},Reload=_=>Task.CompletedTask};
        await MediaReplacement.Replace(mux,job,success,(_,_)=>{},default,dir);
        var expectedRetries=OperatingSystem.IsWindows() ? 1 : 0;
        Require(retries==expectedRetries && fallback==expectedRetries && File.GetAttributes(target)==attrs && !File.Exists(backup) && !File.Exists(source),"Retry and attributes");
        var same=await mux.Open(target,default);
        same.OutputPath=target;
        same.Metadata.Title="Atomic";
        await MediaReplacement.Replace(mux,same,success,(_,_)=>{},default,dir);
        Require((await mux.Open(target,default)).Metadata.Title=="Atomic" && File.GetAttributes(target)==attrs,"Same path replacement");
        PlatformFiles.Writable(target);
        using var pipe=new EpisodeEmbedQueue();
        var never=new TaskCompletionSource<ToolPair?>();
        Require(await pipe.Prepare(target,[],new(),never.Task,(_,_)=>throw new Exception(),(_,_)=>{})==target,"Fast path");
        var mp4=Directory.GetFiles(root,"*.soft.mp4").Single();
        Require(EpisodeEmbedQueue.FastStart(mp4),"Missing faststart index");
        var fast=new AppPreferences{EmbedBeforeSend=true,ContainerRule=2};
        Require(await pipe.Prepare(mp4,[],fast,never.Task,(_,_)=>throw new Exception(),(_,_)=>{})==mp4,"Faststart no-op");
        var tail=Directory.GetFiles(root,"*S01E01.mp4").Single();
        Require(!EpisodeEmbedQueue.FastStart(tail),"Fixture must have tail metadata");
        var remux=await pipe.Prepare(tail,[],fast,Task.FromResult<ToolPair?>(pair),(_,_)=>throw new Exception(),(_,_)=>{});
        Require(remux!=tail && EpisodeEmbedQueue.FastStart(remux),"Faststart conversion");
        var changed=await mux.Open(target,default);
        changed.OutputPath=target;
        File.SetLastWriteTimeUtc(target,DateTime.UtcNow.AddMinutes(-10));
        try {await MediaReplacement.Replace(mux,changed,success,(_,_)=>{},default,dir);throw new Exception("Stale source");}
        catch(IOException ex) when(ex.Message.StartsWith("Source changed")) {}
        try {await MediaReplacement.Validate(mux,changed with {TotalDurationMs=90000},default);throw new Exception("Invalid duration");}
        catch(InvalidDataException) {}
        Console.WriteLine("Replacement rollback, crash recovery, cancellation, ReadOnly and no-op passed");
    }
}
