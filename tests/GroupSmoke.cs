using LibVLCSharp.Shared;
namespace SideRow.Desktop;

public partial class MainWindow
{
    partial void ConfigureSmoke()
    {
        useHistory=false;
        Opened+=async (_,_)=>{
            string root=Environment.GetEnvironmentVariable("WT_TEST_DIR")!;
            string file(string key)=>Path.Combine(root,key);
            var me=Environment.GetCommandLineArgs().Last();
            bool owner=me=="Host";
            void log(string s)=>File.AppendAllText(file(me+".log"),$"{TimelineSync.Now} {s} rev {revision}\n");
            async Task wait(Func<bool> ok,string step)
            {
                for(int n=0;n<600;n++) {if(ok()) {log(step);return;} await Task.Delay(40);}
                throw new Exception(step);
            }
            async Task barrier(string stage)
            {
                File.WriteAllText(file(stage+me),"");
                await wait(()=>Directory.GetFiles(root,stage+"*").Length==4,stage);
            }
            try
            {
                Volume.Value=0;
                prefs=prefs with {DisplayName=me};
                RoomNameBox.Text=me;
                LoadVideo(Path.GetFullPath("tests/fixtures/early.mp4"),[]);
                await wait(()=>Duration>20000 && player.State==VLCState.Paused,"decoder");
                if(owner)
                {
                    prefs = prefs with { DefaultKnockToJoin = true };
                    StartRoom(true,true);
                    await wait(()=>CopyInviteButton.IsVisible,"created");
                    File.WriteAllText(file("tmp"),InviteBox.Text);
                    File.Move(file("tmp"),file("invite"));
                    await wait(()=>approvalId!="","first"); Decide("accept");
                    await wait(()=>ready && revision>0,"paired");
                    await Task.Delay(400);
                    Toggle();
                    await wait(()=>player.IsPlaying && running,"playing");
                    var rev=revision;
                    File.WriteAllText(file("late"),"");
                    for(int i=0;i<2;i++) {await wait(()=>approvalId!="","join");Decide("accept");}
                    await wait(()=>members.Length==4 && members.All(x=>x.Ready),"group ready");
                    if(revision!=rev || !running) throw new Exception("interrupted");
                }
                else
                {
                    await wait(()=>File.Exists(file(me=="Alex"?"invite":"late")),"join");
                    InviteBox.Text=File.ReadAllText(file("invite"));
                    StartRoom(false,true);
                }
                await wait(()=>members.Length==4 && running && player.IsPlaying && revision>0,"snapshot");
                if(Environment.GetEnvironmentVariable("WT_TEST_SITES")=="1")
                {
                    await CheckGroupSites(me,file,log,wait);
                    log("PASS");
                    return;
                }
                await barrier("sync");
                if(me=="Derya") Toggle();
                await wait(()=>!running && !player.IsPlaying && ActionText.Text==(me=="Derya"?"You paused":"Derya paused"),"pause attribution");
                if(owner) peer!.Send(new {op="permissions",hostOnly=true});
                await wait(()=>hostOnly,"host only");
                var before=revision;
                if(!owner) Send(new("play",Hash:identity));
                await barrier("lock");
                await Task.Delay(350);
                if(running || revision!=before) throw new Exception("permission bypass");
                await barrier("blocked");
                if(owner) peer!.Send(new {op="permissions",hostOnly=false});
                await wait(()=>!hostOnly,"allowed");
                await barrier("race");
                if(me=="Alex" || me=="Kai") peer!.Send(new {op="send",value=new Frame("seek",epoch,++outSeq,before,"guest",identity,Position:me=="Alex"?4000:8000)});
                await wait(()=>revision==before+1 && (Math.Abs(player.Time-4000)<200 || Math.Abs(player.Time-8000)<200),"winner");
                // VLC can report the target time before a paused seek finishes.
                // Finish the competing-seek test on every peer before starting
                // the separate, time-bounded replacement handshake.
                await wait(()=>TimelineSync.Now > settle && player.State==VLCState.Paused && ready && BothReady,"seek settled");
                await barrier("applied");
                if(owner)
                {
                    await PauseForReplacement();
                    if(expectedAcks.Count!=0)
                        throw new Exception("missing replacement ACK from " +
                            string.Join(", ", members.Where(m=>expectedAcks.Contains(m.PeerId)).Select(m=>m.Name)));
                    log("aggregate ACK");
                    peer!.Send(new {op="kick",peerId=members.Single(x=>x.Name=="Kai").PeerId});
                }
                await wait(()=>me=="Kai"?peer==null:members.Length==3,"kick");
                await barrier("done");
                log("PASS");
            }
            catch(Exception e) { log($"FAIL {e} {RoomHelp.Text} {ActionText.Text} {ReadySummary} {player.Time}"); }
            finally { Close(); }
        };
    }
}
