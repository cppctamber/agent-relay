using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using System.Threading;
using UI=System.Windows.Automation.AutomationElement;
namespace AgentRelay {
 internal static class Meter {
    internal static List<object> Parse(string line,DateTimeOffset now){
        var rows=new List<object>();var names=new HashSet<string>();
        foreach(Match m in Regex.Matches(line,@"\b(Weekly \(7 day\)|Weekly Fable|Fable limit)\s+(\d{1,3}(?:\.\d+)?)\s*%\s+Resets\s+([A-Za-z]{3}, \d{1,2} [A-Za-z]{3} \d{4} at \d{1,2}:\d{2} [ap]m)\b",RegexOptions.IgnoreCase)){
            var label=m.Groups[1].Value.IndexOf("Fable",StringComparison.OrdinalIgnoreCase)>=0?"Weekly Fable":"Weekly (7 day)";
            double used=Double.Parse(m.Groups[2].Value,CultureInfo.InvariantCulture);
            DateTimeOffset reset;
            if(used>100||!names.Add(label))return new List<object>();
            if(!DateTimeOffset.TryParseExact(m.Groups[3].Value,"ddd, d MMM yyyy 'at' h:mm tt",CultureInfo.InvariantCulture,DateTimeStyles.AssumeLocal,out reset)||reset<=now)continue;
            rows.Add(new{window=label,usedPercent=used,remainingPercent=100-used,resetsAt=reset.ToString("o")});
        }
        return rows;
    }
    static string Claude(string root){
        var walk=TreeWalker.RawViewWalker;
        var filter=new PropertyCondition(UI.NameProperty,"USAGE");
        for(int attempt=0;attempt<3;attempt++){
            if(attempt>0)Thread.Sleep(800);
            foreach(string kind in new[]{"sidebar","dialog"}){
                var match=new PropertyCondition(UI.NameProperty,kind=="sidebar"?"ACCOUNT & USAGE":"Account & Usage");
                int count=0;List<object> result=null;
                foreach(var proc in Process.GetProcessesByName("Code"))using(proc){
                    try{
                        if(proc.MainWindowHandle==IntPtr.Zero)continue;
                        var window=UI.FromHandle(proc.MainWindowHandle);
                        foreach(UI candidate in window.FindAll(TreeScope.Descendants,match)){
                            if(candidate.Current.IsOffscreen||candidate.Current.ControlType!=(kind=="sidebar"?ControlType.Button:ControlType.Window))continue;
                            var panel=kind=="sidebar"?walk.GetParent(candidate):candidate;
                            var heading=panel.FindFirst(TreeScope.Descendants,filter);
                            if(heading==null||heading.Current.IsOffscreen)continue;
                            if(++count>1)return "ambiguous";
                            var words=new List<string>();
                            UI next=walk.GetNextSibling(heading);
                            for(int k=0;next!=null&&k<20;k++,next=walk.GetNextSibling(next)){
                                var c=next.Current;
                                if(c.ControlType==ControlType.Button)break;
                                if(c.IsOffscreen)continue;
                                if(c.ControlType==ControlType.Text)words.Add(c.Name.Trim());
                                foreach(UI text in next.FindAll(TreeScope.Descendants,new PropertyCondition(UI.ControlTypeProperty,ControlType.Text)))
                                    if(!text.Current.IsOffscreen)words.Add(text.Current.Name.Trim());
                            }
                            result=Parse(String.Join(" ",words),DateTimeOffset.Now);
                        }
                    }catch(ElementNotAvailableException){}catch(InvalidOperationException){}
                }
                if(result!=null&&result.Count>0){
                    var q=new{provider="claude",source="vscode-"+kind,scope="account",state="observed",observedAt=DateTimeOffset.Now.ToString("o"),windows=result};
                    Json.Save(Path.Combine(root,"claude.js"),"window.claude="+Json.Of(q)+";\n");return "vscode-"+kind;
                }
            }
        }
        return "unavailable";
    }
    internal static void Collect(string root,Settings config){
        string dir=Path.Combine(root,"state");
        var started=Relay.Time();
        string node="unavailable",claude="unavailable";
        using(var guard=new FileStream(Path.Combine(dir,"meter.guard"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None)){
            try{
                if(File.Exists(config.NodePath)&&File.Exists(Path.Combine(root,"activity.mjs"))){
                    var start=new ProcessStartInfo(config.NodePath,"activity.mjs"){WorkingDirectory=root,UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,RedirectStandardOutput=true};
                    using(var proc=Process.Start(start)){
                        proc.OutputDataReceived+=(sender,data)=>{};proc.BeginOutputReadLine();
                        if(proc.WaitForExit(90000))node=proc.ExitCode==0?"ok":"failed";
                        else {proc.Kill();node="timeout";}
                    }
                }
            }catch(Exception){node="failed";}
            try{claude=Claude(root);}catch(Exception){claude="failed";}
            Json.Save(Path.Combine(dir,"meter.json"),Json.Of(new{started,finished=Relay.Time(),activity=node,claude,minutes=config.RefreshMinutes}));
        }
    }
 }
}
