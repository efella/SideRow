using LibVLCSharp.Shared;
using System.Diagnostics;

namespace SideRow.Desktop;

public partial class MainWindow
{
    partial void ConfigureSmoke()
    {
        useHistory=false;
        Opened+=async (_,_)=>{
            Volume.Value=0;
            var owner=Environment.GetCommandLineArgs().Contains("--owner");
            var root=Environment.GetEnvironmentVariable("WT_TEST_DIR")!;
            EmbeddedSubtitleRegistry.Root=Path.Combine(root,"embedded");
            var log=Path.Combine(root,owner?"host.log":"guest.log");
            void Log(string msg)=>File.AppendAllText(log,msg+"\n");
            async Task Wait(Func<bool> ok,string step)
            {
                var timer=Stopwatch.StartNew();
                while(!ok())
                {
                    if(timer.ElapsedMilliseconds>25000) throw new Exception(step+" "+transfer.State+" "+TransferInfo.Text+" "+StatusText.Text);
                    await Task.Delay(50);
                }
                Log(step);
            }
            try
            {
                var invite=Path.Combine(root,"invite");
                var mux=new MuxCoordinator((await toolDiscovery)!);
                if(owner)
                {
                    var path=Path.Combine(root,"Dizi.S01E01.mkv");
                    var sub=Path.ChangeExtension(path,"tur.srt");
                    File.Copy("tests/fixtures/sample.mkv",path);
                    File.WriteAllText(sub,"1\n00:00:00,100 --> 00:00:01,900\nÇağrı İstanbul şüphe\n");
                    LoadVideo(path,[sub]);
                    await Wait(()=>player.IsSeekable && player.State==VLCState.Paused,"Loaded");
                    SeekLocal(3400);
                    await Task.Delay(300);
                    var job=await mux.Open(path,default);
                    job.OutputPath=Path.ChangeExtension(path,"edited.mkv");
                    job.Metadata.Title="Solo test";
                    await ReplaceVideo(this,mux,job,default,(_,_)=>{});
                    if(!loaded || player.State!=VLCState.Paused || Math.Abs(player.Time-3400)>1100) throw new Exception("Solo position "+player.Time);
                    Log("Solo decoder release and reload");
                    prefs=prefs with {EmbedBeforeSend=true,ReplaceMerged=true,DefaultKnockToJoin=true};
                    StartRoom(true,true);
                    await Wait(()=>CopyInviteButton.IsVisible,"Room");
                    File.WriteAllText(invite+".tmp",InviteBox.Text);
                    File.Move(invite+".tmp",invite);
                    await Wait(()=>AcceptButton.IsVisible,"Request");
                    peer!.Send(new{op="accept"});
                    await Wait(()=>epoch!="","Connected");
                    OfferMovie();
                    await Wait(()=>transfer.State=="sent","Sent single file");
                    if(!File.Exists(sub) || Sidecar.Find(path).Length!=0 || File.Exists(path+".subbs_bak")) throw new Exception("Duplicate or backup");
                    if((await mux.Open(path,default)).Tracks.Count(t=>t.TrackType=="subtitle")!=2) throw new Exception("Local replacement");
                }
                else
                {
                    await Wait(()=>File.Exists(invite),"Invite");
                    InviteBox.Text=File.ReadAllText(invite);
                    StartRoom(false,true);
                    await Wait(()=>transfer.State=="incoming","Offer");
                    if(transfer.Subs!=0) throw new Exception("Offered sidecars");
                    SaveMovie(Directory.CreateDirectory(Path.Combine(root,"received")).FullName);
                    await Wait(()=>transfer.State=="received","Received");
                    if(transfer.Files is not [var file]) throw new Exception("Multiple files");
                    var job=await mux.Open(file,default);
                    if(!job.Tracks.Any(t=>t.TrackType=="subtitle" && t.Language=="tur")) throw new Exception("Missing embedded Turkish");
                }
                var flag=Path.Combine(root,owner?"host.done":"guest.done");
                File.WriteAllText(flag,"");
                await Wait(()=>File.Exists(Path.Combine(root,owner?"guest.done":"host.done")),"Both verified");
                if(owner)
                {
                    var second=Path.Combine(root,"Dizi.S01E02.mkv");
                    File.Copy("tests/fixtures/sample.mkv",second);
                    File.WriteAllText(Path.ChangeExtension(second,"tur.srt"),"1\n00:00:00,100 --> 00:00:01,900\nTürkçe bölüm\n");
                    prefs=prefs with {ReplaceMerged=false};
                    pendingSeason=new([movie,second],0,false);
                    await OfferSeason();
                    await Wait(()=>transfer.State=="sent" && transfer.Count==2,"Temporary season sent");
                    if(Directory.GetFiles(root,".subbs-*").Length!=0 || Sidecar.Find(second).Length!=1 ||
                        (await mux.Open(second,default)).Tracks.Count(t=>t.TrackType=="subtitle")!=1) throw new Exception("Temporary upload cleanup");
                }
                else
                {
                    await Wait(()=>transfer.State=="incoming" && transfer.Count==2,"Season listing");
                    SaveMovie(Directory.CreateDirectory(Path.Combine(root,"season")).FullName);
                    await Wait(()=>transfer.State=="received" && queue.Length==2,"Incremental season download");
                    foreach(var item in queue)
                        if(item.Files is not [var file] || (await mux.Open(file,default)).Tracks.Count(t=>t.TrackType=="subtitle")!=2) throw new Exception("Season merge");
                }
                File.WriteAllText(flag+"2","");
                await Wait(()=>File.Exists(Path.Combine(root,owner?"guest.done2":"host.done2")),"Season verified");
                Log("PASS");
            }
            catch(Exception e) {Log("FAIL "+e);}
            finally { Close(); }
        };
    }
}
