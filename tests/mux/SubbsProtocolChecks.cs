using System.Diagnostics;
using System.Text;
using System.Text.Json;
using WatchTogether.Desktop;
using static DependencyChecks;

internal static class SubbsProtocolChecks
{
    internal static async Task Run(string root,ToolPair pair)
    {
        async Task<string> FF(params string[] args)
        {
            var info=ToolPlatform.Start(pair.Ffmpeg);
            foreach(var arg in new[]{"-nostdin","-v","error","-n"}.Concat(args)) info.ArgumentList.Add(arg);
            using var child=Process.Start(info)!;
            var stderr=child.StandardError.ReadToEndAsync();
            var data=await child.StandardOutput.ReadToEndAsync();
            await child.WaitForExitAsync();
            Require(child.ExitCode==0,await stderr);
            return data;
        }

        var client=new SubbsClient(pair);
        Require((await client.Request("hello",default)).GetProperty("version").GetInt32()==1,"hello");
        var mux=new MuxCoordinator(pair);
        var stem=Path.Combine(root,"İzle & (film) S01E01");
        foreach(var ext in new[]{"mkv","mp4","m4v","mov","webm","avi","ts"})
        {
            var file=stem+"."+ext;
            await FF("-f","lavfi","-i","color=size=160x90:duration=2","-c:v",ext=="webm"?"libvpx-vp9":"mpeg4",file);
            var media=await client.Request("probe",default,file);
            Require(media.GetProperty("container").GetString()==ext,"Probe "+ext);
            var converted=await mux.Open(file,default);
            converted.OutputPath=Path.Combine(root,ext+"-copy.mkv");
            await mux.SaveAs(converted,default,(_,_)=>{});
            Require((await mux.Open(converted.OutputPath,default)).Tracks[0].CodecName==converted.Tracks[0].CodecName,"Copy "+ext);
        }
        var input=stem+".mkv";
        var srt=stem+".tur.srt";
        const string turkish="Çağrı • Iğdır, İstanbul, şüphe ve özgürlük.";
        await File.WriteAllTextAsync(srt,"1\n00:00:00,100 --> 00:00:01,900\n"+turkish+"\n",new UTF8Encoding(false));
        Require((await mux.Scan(root,default)).Any(row=>row.VideoPath==input && row.Subtitles.Any(s=>s.Language=="tur")),"season");
        var original=await File.ReadAllBytesAsync(input);
        var job=await mux.Open(input,default);
        await mux.Add(job,new(srt,"tur",true,false),default);
        job.OutputPath=stem+".saved.mkv";
        job.Metadata.Title="Çalışma & test";
        job.Chapters=[new("1","Giriş",0,null)];
        job.Tracks.Last().DelayMs=150;
        var seen=false;
        await mux.SaveAs(job,default,(p,_)=>seen|=p==100);
        var saved=await mux.Open(job.OutputPath,default);
        Require(seen && saved.Metadata.Title==job.Metadata.Title && saved.Chapters?.First().Title=="Giriş","Progress, metadata, chapter");
        Require(saved.Tracks.Last() is {Language:"tur",IsForced:true},"Subtitle tags");
        var text=await FF("-i",job.OutputPath,"-map","0:s:0","-f","srt","pipe:1");
        Require(text.Contains(turkish) && text.Contains("00:00:00,250"),"UTF-8 or delay: "+text);
        job.OutputPath=stem+".collision.mkv";
        try
        {
            await mux.SaveAs(job,default,(_,_)=>File.WriteAllText(job.OutputPath,"concurrent writer"));
            throw new Exception("Replaced a late collision");
        }
        catch(IOException) {}
        Require(File.ReadAllText(job.OutputPath)=="concurrent writer","Late destination changed");
        job.OutputPath=input;
        try {await client.Request("mux",default,job:job);throw new Exception("Allowed overwrite");}
        catch(InvalidOperationException) {}
        Require(original.SequenceEqual(File.ReadAllBytes(input)),"Original changed");
        job.OutputPath=stem+".new.mov";
        job.Tracks.Last().CodecName="ass";
        bool warning=false;
        var plan=await client.Request("plan",default,job:job,warning:s=>warning|=s.Contains("ASS"));
        Require(warning && plan.GetProperty("argv").EnumerateArray().Any(a=>a.GetString()=="mov_text"),"ASS warning");
        job.Tracks.Last().CodecName="hdmv_pgs_subtitle";
        Require((await mux.Plan(job,default)).HasBlockingErrors,"Bitmap in MOV");
        job.Tracks.Last().CodecName="subrip";
        job.OutputPath=stem+".soft.mp4";
        await mux.SaveAs(job,default,(_,_)=>{});
        Require((await mux.Open(job.OutputPath,default)).Tracks.Any(t=>t.CodecName=="mov_text"),"Soft MP4 subtitle");
        job.Tracks.Last().SubtitleMode="burnIn";
        job.OutputPath=stem+".burn.mkv";
        if(pair.BurnIn)
        {
            await mux.SaveAs(job,default,(_,_)=>{});
            var burned=await mux.Open(job.OutputPath,default);
            Require(burned.Tracks.All(t=>t.TrackType!="subtitle") && burned.Tracks[0].CodecName=="h264","Burn-in");
        }
        else
        {
            try { await mux.Plan(job,default);throw new Exception("Ungated burn-in"); }
            catch(InvalidOperationException) {}
        }
        job.OutputPath=stem+".cancel.mkv";
        var longInput=Path.Combine(root,"long.mkv");
        await FF("-stream_loop","9999","-i",input,"-c","copy",longInput);
        var longJob=await mux.Open(longInput,default);
        longJob.OutputPath=job.OutputPath;
        using var cts=new CancellationTokenSource();
        var run=mux.SaveAs(longJob,cts.Token,(_,_)=>{});
        bool started=false;
        while(!run.IsCompleted)
        {
            // The Rust muxer creates this private directory immediately before
            // spawning FFmpeg. A fast stream copy can close mux.mkv between polls.
            if(Directory.EnumerateDirectories(root,".subbs-*").Any())
            {
                started=true;
                cts.Cancel();
                break;
            }
            await Task.Delay(2);
        }
        try { await run; throw new Exception("Cancel missed"); }
        catch(OperationCanceledException) {}
        Require(started && !File.Exists(longJob.OutputPath) && !Directory.EnumerateFileSystemEntries(root,".subbs-*").Any(),"Cancel cleanup");
        Console.WriteLine("Protocol, seven copies, Turkish Save As and in-flight cancellation passed");
    }
}
