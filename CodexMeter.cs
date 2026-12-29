// Copyright (C) 2026 Yjiae
// SPDX-License-Identifier: GPL-3.0-only
// Distributed without warranty. See LICENSE for the full terms.

// csc /target:winexe /optimize+ /codepage:65001 /r:System.Web.Extensions.dll /win32icon:CodexMeter.ico CodexMeter.cs
using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;
using Map = System.Collections.Generic.Dictionary<string, object>;

[assembly: System.Reflection.AssemblyVersion("1.2.6.0")]
[assembly: System.Reflection.AssemblyInformationalVersion("1.2.6")]

static class IndexDb
{
    const string Sql = "winsqlite3.dll";
    [DllImport(Sql, CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_open_v2(byte[] name, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Sql, CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_close(IntPtr db);
    [DllImport(Sql, CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_prepare_v2(IntPtr db, byte[] text, int length, out IntPtr stmt, IntPtr tail);
    [DllImport(Sql, CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Sql, CallingConvention=CallingConvention.Cdecl)] static extern IntPtr sqlite3_column_text16(IntPtr stmt, int col);
    [DllImport(Sql, CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_finalize(IntPtr stmt);

    public static List<string[]> Threads(string home, long since)
    {
        if (!Directory.Exists(home)) return new List<string[]>();
        var file=Directory.GetFiles(home,"state_*.sqlite").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        if (file==null) return new List<string[]>();
        IntPtr db=IntPtr.Zero;
        try {
            if (sqlite3_open_v2(Encoding.UTF8.GetBytes(file+"\0"),out db,1,IntPtr.Zero)!=0) throw new IOException();
            var columns=new HashSet<string>(Query(db,"PRAGMA table_info(threads)",2).Select(r=>r[1]));
            if (columns.Count==0) return new List<string[]>();
            bool edges=Query(db,"SELECT 1 FROM sqlite_master WHERE type='table' AND name='thread_spawn_edges'",1).Count>0;
            string title=columns.Contains("name") ? "coalesce(nullif(t.name,''),t.title)" : "t.title";
            string owner=columns.Contains("creator_account_id") ? "coalesce(t.creator_account_id,'')" : "''";
            if (columns.Contains("creator_user_id")) owner+="||':'||coalesce(t.creator_user_id,'')";
            string sql="SELECT t.id,"+(edges?"s.parent_thread_id":"''")+",substr("+title+",1,150),"+
                "t.rollout_path,t.created_at,t.updated_at,"+(columns.Contains("model")?"t.model":"''")+","+owner+
                " FROM threads t"+(edges?" LEFT JOIN thread_spawn_edges s ON s.child_thread_id=t.id":"")+
                " WHERE t.updated_at>="+since+
                (columns.Contains("thread_source")?" AND coalesce(t.thread_source,'')!='guardian_review'":"")+
                " ORDER BY t.updated_at DESC,"+(columns.Contains("updated_at_ms")?" t.updated_at_ms DESC,":"")+" t.id DESC";
            return Query(db,sql,8);
        } finally { if (db!=IntPtr.Zero) sqlite3_close(db); }
    }

    static List<string[]> Query(IntPtr db,string sql,int fields)
    {
        var result=new List<string[]>();
        IntPtr stmt=IntPtr.Zero;
        try {
            var query=Encoding.UTF8.GetBytes(sql+"\0");
            if (sqlite3_prepare_v2(db, query, -1, out stmt, IntPtr.Zero) != 0) throw new IOException();
            int status;
            while ((status=sqlite3_step(stmt)) == 100) {
                var row = new string[fields];
                for (int i=0; i<row.Length; i++)
                    row[i] = Marshal.PtrToStringUni(sqlite3_column_text16(stmt,i)) ?? "";
                result.Add(row);
            }
            if (status!=101) throw new IOException();
        } finally {
            if (stmt!=IntPtr.Zero) sqlite3_finalize(stmt);
        }
        return result;
    }
}

class QuotaCycle
{
    public QuotaProgress Progress;
    public long End;
    public double Stamp, Used, Weight;
    public double Share(double weight) { return Weight>0 ? Used*weight/Weight : 0; }
}

struct Charge
{
    public double At, Weight;
    public long Tokens;
}

// 以本轮每个整数百分点首次出现的时间校准，日志可能来自多个并行对话。
sealed class QuotaProgress
{
    readonly double[] first=new double[101];
    readonly List<Charge> charges=new List<Charge>();
    int highest=-1;
    bool dirty=true;
    double step,spent;

    public void Observe(double at,double used)
    {
        if (used<0 || used>100 || used!=(int)used) return;
        int n=(int)used;
        if (first[n]>0 && first[n]<=at) return;
        first[n]=at; highest=Math.Max(highest,n);
        dirty=true;
    }
    public void Add(Charge charge)
    {
        charges.Add(charge);
        if (!dirty && charge.At>first[highest]) spent+=charge.Weight;
        else dirty=true;
    }
    static double Calibrate(List<double> history)
    {
        // 至少五个完整区间。近期按消耗量加权，避免短暂的异常低值拉低基准。
        if (history.Count<5) return 0;
        var recent=history.Skip(Math.Max(0,history.Count-7)).OrderBy(v=>v).ToArray();
        double half=recent.Sum()/2,weighted=0;
        foreach (double v in recent) {
            weighted=v;
            if ((half-=v)<=0) break;
        }
        double last=history[history.Count-1];
        history.Sort();
        double median=(history[(history.Count-1)/2]+history[history.Count/2])/2;
        return Math.Max(.75*median,.5*weighted+.375*last+.125*median);
    }
    public double? Estimate(double used)
    {
        if (used!=highest || highest<=0 || highest>=100) return null;
        if (dirty) {
            // 仅在整数变化或收到乱序记录时重建区间。初次读到的区间可能不完整。
            charges.Sort((a,b)=>a.At.CompareTo(b.At));
            var history=new List<double>();
            int i=0,previous=-1;
            bool anchored=false;
            foreach (int n in Enumerable.Range(0,highest+1).Where(v=>first[v]>0).OrderBy(v=>first[v])) {
                if (n<=previous) continue;
                double cost=0;
                while (i<charges.Count && charges[i].At<=first[n]) cost+=charges[i++].Weight;
                if (anchored && n==previous+1 && cost>0) history.Add(cost);
                anchored=previous>=0;
                previous=n;
            }
            step=Calibrate(history);
            spent=0;
            while (i<charges.Count) spent+=charges[i++].Weight;
            dirty=false;
        }
        if (step<=0) return null;
        // 未收到新的整数快照前不跨越下一档。
        return used+Math.Min(.99,Math.Round(spent/step,2,MidpointRounding.AwayFromZero));
    }
}

class CycleUsage
{
    public long Tokens;
    public double Weight;
    public readonly List<Charge> Recent=new List<Charge>();
}

class Chat
{
    public string Name, Parent, Model, Speed;
    public long Created, Updated, Position, LastTotal, TotalTokens;
    public double LastActivity, Started;
    public readonly Dictionary<QuotaCycle,CycleUsage> Usage=new Dictionary<QuotaCycle,CycleUsage>();
    public readonly List<Charge> Unassigned=new List<Charge>();
    public bool Active { get { return Started>0; } }
    public readonly List<Period> Runs=new List<Period>();
}

struct Period
{
    public readonly double Start, End;
    public Period(double start,double end) { Start=start; End=end; }

    // 按起点排序，只计尚未覆盖的运行时段。
    public static IEnumerable<Period> DistinctRuns(List<Period> runs,double now)
    {
        runs.Sort((a,b)=>a.Start.CompareTo(b.Start));
        double through=0;
        foreach (var run in runs) {
            double start=Math.Max(through,run.Start),end=Math.Min(run.End,now);
            if (end<=start) continue;
            yield return new Period(start,end);
            through=end;
        }
    }
}

class Row
{
    const int BlockSeconds=600; // 每段累计的实际运行秒数。
    struct Sample { public double At, Percent; }
    List<Sample> history=new List<Sample>();

    public string Name;
    public bool Active;
    public double Cost, Time, Percent, ThisWeek, Seconds, TotalSeconds, PerHour;
    public double HistoryPercent, HistorySeconds;
    public Color RateBar;
    public double LifetimeRate { get { return TotalSeconds>0 ? Percent*3600/TotalSeconds : 0; } }
    public long Tokens, TotalTokens;
    public readonly List<Period> Runs=new List<Period>();

    public void AddSample(double at,double percent)
    {
        HistoryPercent+=percent;
        if (percent>0) history.Add(new Sample { At=at, Percent=percent });
    }

    // 主对话与子代理的重叠时段只计一次。
    public void Measure(double weekStart, double historyStart, double now, List<double> blocks)
    {
        history.Sort((a,b)=>a.At.CompareTo(b.At));
        int i=0;
        double block=0,next=BlockSeconds;
        foreach (var run in Period.DistinctRuns(Runs,now)) {
            double start=run.Start,end=run.End;
            TotalSeconds+=end-start;
            Seconds+=Math.Max(0,end-Math.Max(weekStart,start));
            start=Math.Max(historyStart,start);
            if (start>=end) continue;
            // 按实际运行时间分段。空闲间隔不推进时钟，尾段和未匹配的消耗保留原值。
            while (i<history.Count && history[i].At<start) i++;
            double elapsed=HistorySeconds;
            HistorySeconds+=end-start;
            while (next<=HistorySeconds) {
                double boundary=start+(next-elapsed);
                while (i<history.Count && history[i].At<=boundary) block+=history[i++].Percent;
                if (block>0) blocks.Add(block);
                block=0;
                next+=BlockSeconds;
            }
            while (i<history.Count && history[i].At<=end) block+=history[i++].Percent;
        }
        history=null;
        Runs.Clear();
    }
}

class Meter
{
    public const long Week = 604800;
    public static readonly DateTime Epoch = new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc);
    readonly string home;
    readonly Dictionary<string,Chat> chats = new Dictionary<string,Chat>();
    readonly List<Period> weekRuns=new List<Period>();
    readonly JavaScriptSerializer json = new JavaScriptSerializer();
    readonly byte[] buffer = new byte[131072];
    const int ActiveLimit=1800; // 长时间无更新的异常退出会话不再显示为运行中。
    const int RateSeconds=600; // 近期消耗的平滑窗口，单位为秒。
    const int SingleWindow=5*86400; // 单任务均速的滚动窗口，单位为秒。
    const int TrendSeconds=1800; // 可用时长预测的长期窗口，单位为秒。
    const double NewWeight=.2; // 每分钟新样本在指数平滑中的权重。
    public const double LowBalance=10; // 低于该剩余百分比时只参考运行中对话。
    long forecastMinute=-1;
    public double ForecastRate { get; private set; }
    public double SingleRate { get; private set; }
    public double WeekSeconds { get; private set; }
    const int ResetTolerance=120; // 同一额度周期的重置时间可能相差数秒。
    readonly List<QuotaCycle> cycles=new List<QuotaCycle>();
    long checkedAt;
    QuotaCycle current;
    string account;
    public long Reset { get { return current==null?0:current.End; } }
    public double? EstimatedUsed { get; private set; }
    public double Used { get { return EstimatedUsed ?? (current==null?0:current.Used); } }
    public Meter(string folder) { home=folder; }

    // OpenAI 个人版标准速率，每百万未缓存输入、缓存输入、输出的点数。
    // https://help.openai.com/en/articles/12642688
    static double Cost(Chat chat, long input, long cached, long output)
    {
        double rate=200, discount=.05, generation=5;
        string model=chat.Model;
        switch (model) {
            case "gpt-6.1-sol": case "gpt-6.2-sol": rate=50; break;
            case "gpt-6.1-terra": rate=25; break;
            case "gpt-6-astra": rate=250; discount=.1; break;
            case "gpt-6-sol": rate=50; discount=.1; break;
            case "gpt-6-luna": rate=2.5; discount=.1; break;
            case "gpt-5.6-sol": rate=125; discount=.1; generation=6; break;
            case "gpt-5.6-terra": rate=50; discount=.1; generation=6; break;
            case "gpt-5.6-luna": rate=5; discount=.1; generation=6; break;
            case "gpt-5.2": case "gpt-5.3-codex": rate=43.75; discount=.1; generation=8; break;
        }
        bool recent=model.StartsWith("gpt-6.2") || model.StartsWith("gpt-6.3");
        if (chat.Speed=="priority" || chat.Speed=="fast") rate*=recent ? 2 : 2.5;
        if (chat.Speed=="ultrafast") rate*=recent ? 6 : 8;
        return rate*(input-cached+cached*discount+output*generation)/1000000;
    }

    static object Get(Map m, string k)
    {
        object v;
        return m!=null && m.TryGetValue(k,out v) ? v : null;
    }

    static Map Window(Map msg)
    {
        var limits=Get(msg,"rate_limits") as Map;
        string id=(string)Get(limits,"limit_id");
        if (!String.IsNullOrEmpty(id) && id!="codex") return null;
        var w=Get(limits,"primary") as Map;
        if (Convert.ToInt32(Get(w,"window_minutes"))!=10080) w=Get(limits,"secondary") as Map;
        return Convert.ToInt32(Get(w,"window_minutes"))==10080 ? w : null;
    }

    QuotaCycle Observe(Map window,double at,long now)
    {
        long end=Convert.ToInt64(Get(window,"resets_at"));
        if (end<=0 || at<end-Week-ResetTolerance || at>=end+ResetTolerance) return null;
        var cycle=cycles.Find(q=>Math.Abs(q.End-end)<=ResetTolerance);
        if (cycle==null) cycles.Add(cycle=new QuotaCycle());
        double used=Convert.ToDouble(window["used_percent"]);
        if (end>now) {
            if (cycle.Progress==null) cycle.Progress=new QuotaProgress();
            cycle.Progress.Observe(at,used);
        }
        if (at>cycle.Stamp) {
            cycle.Stamp=at;
            cycle.End=end;
            cycle.Used=used;
        }
        return cycle;
    }

    static void Assign(Chat chat,QuotaCycle cycle,Charge charge,long now)
    {
        CycleUsage usage;
        if (!chat.Usage.TryGetValue(cycle,out usage))
            chat.Usage[cycle]=usage=new CycleUsage();
        if (cycle.Progress!=null) cycle.Progress.Add(charge);
        cycle.Weight+=charge.Weight;
        usage.Weight+=charge.Weight;
        usage.Tokens+=charge.Tokens;
        if (charge.At>now-SingleWindow) usage.Recent.Add(charge);
    }

    // 只解析顶层用量、模型设置及生命周期事件，跳过正文和工具输出。
    void Event(Chat chat, string line, long now)
    {
        var e=json.DeserializeObject(line) as Map;
        var msg=Get(e,"payload") as Map;
        var type=(string)Get(msg,"type");
        if ((string)Get(e,"type")!="event_msg") return;
        if (type=="thread_settings_applied") {
            var cfg=Get(msg,"thread_settings") as Map;
            chat.Model=(string)Get(cfg,"model") ?? chat.Model;
            chat.Speed=(string)Get(cfg,"service_tier");
            return;
        }
        var stamp=DateTime.Parse((string)e["timestamp"],CultureInfo.InvariantCulture,DateTimeStyles.AdjustToUniversal);
        double at=(stamp-Epoch).TotalSeconds;
        if (at<chat.Created) return;
        if (type!="token_count") {
            double start=Convert.ToDouble(Get(msg,"started_at"));
            if (start>0 && start<chat.Created-1) return;
            if (type=="task_started") {
                chat.Started=start>0 && at-start>1 ? start : at;
            } else {
                if (chat.Active) start=chat.Started;
                double duration=Convert.ToDouble(Get(msg,"duration_ms"))/1000;
                if (start==0 && duration>0) start=at-duration;
                if (start>0) chat.Runs.Add(new Period(start,duration>0 ? start+duration : at));
                chat.Started=0;
            }
            chat.LastActivity=at;
            return;
        }
        var cycle=Observe(Window(msg),at,now);
        var info=Get(msg,"info") as Map;
        var total=Get(info,"total_token_usage") as Map;
        var last=Get(info,"last_token_usage") as Map;
        long count=Convert.ToInt64(Get(total,"total_tokens"));
        if (last==null || count==chat.LastTotal) return;
        chat.LastTotal=count;
        long input=Convert.ToInt64(last["input_tokens"]), output=Convert.ToInt64(last["output_tokens"]);
        var charge=new Charge { At=at,Tokens=input+output,
            Weight=Cost(chat,input,Convert.ToInt64(Get(last,"cached_input_tokens")),output) };
        chat.TotalTokens+=charge.Tokens;
        if (cycle==null) chat.Unassigned.Add(charge);
        else Assign(chat,cycle,charge,now);
        chat.LastActivity=at;
    }

    static readonly string[] Types = { "token_count", "task_started", "task_complete", "turn_aborted", "thread_settings_applied" };
    void ReadLog(Chat c, string file, long now)
    {
        using (var f=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete)) {
            long end=f.Length;
            if (end<c.Position) { restart=true; return; }
            if (end==c.Position) return;
            f.Position=c.Position;
            int carry=0;
            bool skip=false;
            while (f.Position<end) {
                int n=f.Read(buffer,carry,(int)Math.Min(buffer.Length-carry,end-f.Position));
                if (n==0) break;
                n+=carry;
                int start=0, lf;
                while ((lf=Array.IndexOf(buffer,(byte)10,start,n-start))>=0) {
                    if (!skip && lf-start<65536) {
                        string head=Encoding.UTF8.GetString(buffer,start,Math.Min(170,lf-start));
                        int pos=head.IndexOf("\"type\":\"event_msg\",\"payload\":{\"type\":\"",StringComparison.Ordinal);
                        if (pos>=0) {
                            int a=head.IndexOf("\"type\":\"",pos+8,StringComparison.Ordinal)+8;
                            int b=head.IndexOf('"',a);
                            if (b>a && Array.IndexOf(Types,head.Substring(a,b-a))>=0) {
                                try { Event(c,Encoding.UTF8.GetString(buffer,start,lf-start),now); }
                                catch (ArgumentException) {} catch (FormatException) {}
                            }
                        }
                    }
                    skip=false;
                    start=lf+1;
                }
                // 下一次从最后一个完整换行点继续。
                if (start>0) c.Position=f.Position-n+start;
                carry=n-start;
                if (carry==buffer.Length) { skip=true; carry=0; }
                if (carry>0) Buffer.BlockCopy(buffer,start,buffer,0,carry);
            }
        }
    }

    bool restart;
    public List<Row> Read(long now)
    {
        var rows=IndexDb.Threads(home,Math.Max(0,checkedAt-ActiveLimit));
        if (restart || (rows.Count>0 && account!=rows[0][7])) {
            if (checkedAt!=0) rows=IndexDb.Threads(home,0);
            account=rows.Count==0 ? null : rows[0][7];
            chats.Clear(); cycles.Clear(); checkedAt=0; restart=false;
        }
        foreach (var r in rows) {
            long updated=long.Parse(r[5]);
            if (r[7]!=account) continue;
            Chat c;
            if (!chats.TryGetValue(r[0],out c))
                chats[r[0]]=c=new Chat { Created=long.Parse(r[4]), Model=r[6] };
            c.Name=String.IsNullOrWhiteSpace(r[2]) ? "未命名对话" : r[2].Replace('\n',' ').Replace('\r',' ').Trim();
            c.Parent=r[1]; c.Updated=updated;
            if (!c.Active && c.Position>0 && updated<checkedAt-10) continue;
            string path=r[3].StartsWith(@"\\?\") ? r[3].Substring(4) : r[3];
            if (File.Exists(path)) try { ReadLog(c,path,now); }
            catch (FileNotFoundException) {} catch (DirectoryNotFoundException) {}
        }
        if (chats.Count!=0) checkedAt=now;
        if (restart) return Read(now);
        var latest=cycles.OrderByDescending(q=>q.Stamp).FirstOrDefault();
        if (latest!=null && latest.End<=now) latest=null;
        if (latest!=current) {
            if (current!=null && current.End<=now) current.Progress=null;
            current=latest;
            EstimatedUsed=null;
            forecastMinute=-1;
            ForecastRate=SingleRate=0;
        }
        WeekSeconds=0;
        if (current==null) return new List<Row>();

        // 个别用量事件没有额度快照，按发生时间匹配已知周期。
        foreach (var chat in chats.Values) {
            for (int i=chat.Unassigned.Count-1;i>=0;i--) {
                var charge=chat.Unassigned[i];
                var cycle=cycles.Where(q=>charge.At>=q.End-Week && charge.At<q.End)
                    .OrderByDescending(q=>q.Stamp).FirstOrDefault();
                if (cycle!=null) Assign(chat,cycle,charge,now);
                if (cycle!=null || charge.At<now-Week) chat.Unassigned.RemoveAt(i);
            }
        }
        EstimatedUsed=current.Progress==null?null:current.Progress.Estimate(current.Used);
        double trend=0;
        long historyStart=now-SingleWindow;
        bool sampleTrend=now/60!=forecastMinute && 100-Used>=LowBalance;
        var grouped=new Dictionary<string,Row>();
        foreach (var pair in chats) {
            var c=pair.Value;
            bool live=c.Active && now-Math.Max(c.Updated,c.LastActivity)<ActiveLimit;
            if (!live && c.TotalTokens==0 && c.Runs.Count==0) continue;
            string root=pair.Key;
            Chat parent;
            for (int i=0;i<16 && chats.TryGetValue(root,out parent) && parent.Parent!="";i++)
                root=parent.Parent;
            Row item;
            if (!grouped.TryGetValue(root,out item))
                grouped[root]=item=new Row { Name=chats.ContainsKey(root)?chats[root].Name:c.Name };
            item.Active|=live;
            item.TotalTokens+=c.TotalTokens;
            item.Runs.AddRange(c.Runs);
            if (c.Active) item.Runs.Add(new Period(c.Started,live ? now : c.LastActivity));
            foreach (var entry in c.Usage) {
                var usage=entry.Value;
                item.Percent+=entry.Key.Share(usage.Weight);
                if (entry.Key==current) {
                    item.Cost+=usage.Weight;
                    item.Tokens+=usage.Tokens;
                }
                if (usage.Recent.Count==0) continue;
                usage.Recent.RemoveAll(s=>s.At<=historyStart);
                foreach (var sample in usage.Recent) {
                    if (sample.At<=now) item.AddSample(sample.At,entry.Key.Share(sample.Weight));
                    if (entry.Key!=current || sample.At<=now-TrendSeconds) continue;
                    // 两个三角核分别归一化，单位为周额度百分点/小时。
                    double age=Math.Max(0,now-sample.At);
                    if (age>=RateSeconds && !sampleTrend) continue;
                    double share=current.Share(sample.Weight);
                    if (age<RateSeconds) item.PerHour+=share*(1-age/RateSeconds)*7200/RateSeconds;
                    if (sampleTrend) trend+=share*(1-age/TrendSeconds)*7200/TrendSeconds;
                }
            }
            item.Time=Math.Max(item.Time,c.LastActivity);
        }
        var result=new List<Row>();
        double percent=0,seconds=0;
        var blocks=new List<double>();
        long weekStart=Reset-Week;
        weekRuns.Clear();
        foreach (var r in grouped.Values) {
            bool listed=r.Tokens!=0 || r.Active;
            if (listed) foreach (var run in r.Runs)
                if (run.End>weekStart) weekRuns.Add(run);
            r.Measure(weekStart,historyStart,now,blocks);
            if (r.HistoryPercent>0 && r.HistorySeconds>0) {
                percent+=r.HistoryPercent;
                seconds+=r.HistorySeconds;
            }
            if (!listed) continue;
            r.ThisWeek=current.Share(r.Cost);
            result.Add(r);
        }
        foreach (var run in Period.DistinctRuns(weekRuns,now))
            WeekSeconds+=Math.Max(0,run.End-Math.Max(weekStart,run.Start));
        SingleRate=seconds>0 ? AdjustedUsage(percent,blocks)*3600/seconds : 0;
        UpdateForecast(result,trend,now/60);
        return result;
    }

    static double AdjustedUsage(double percent,List<double> blocks)
    {
        const double MaxExtension=1.10; // 相比原均速，预测时长最多增加 10%。
        int tail=blocks.Count/20; // 仅缩尾最高的 5%，不足 20 段时不处理。
        if (tail==0) return percent;
        blocks.Sort();
        int limit=blocks.Count-tail-1;
        double excess=0;
        for (int i=limit+1;i<blocks.Count;i++) excess+=blocks[i]-blocks[limit];
        return Math.Max(percent-excess,percent/MaxExtension);
    }

    void UpdateForecast(List<Row> rows,double trend,long minute)
    {
        if (!rows.Any(r=>r.Active) || 100-Used<LowBalance) {
            forecastMinute=-1;
            ForecastRate=rows.Where(r=>r.Active).Sum(r=>r.PerHour);
            return;
        }
        if (minute==forecastMinute) return;
        double sample=(rows.Sum(r=>r.PerHour)+trend)/2;
        if (sample<=0) {
            ForecastRate=0;
            forecastMinute=-1;
            return;
        }
        ForecastRate=forecastMinute>=0 && minute==forecastMinute+1
            ? (1-NewWeight)*ForecastRate+NewWeight*sample : sample;
        forecastMinute=minute;
    }
}


struct Glide
{
    public float Value;
    float from,goal;
    int start;
    public bool Moving { get { return Value!=goal; } }

    public void Set(float target,bool instant=false)
    {
        if (goal==target && !instant) return;
        from=Value; goal=target; start=Environment.TickCount;
        if (instant) Value=target;
    }
    public void Step()
    {
        if (!Moving) return;
        float left=1-unchecked(Environment.TickCount-start)/135f;
        Value=left<=0 ? goal : goal+(from-goal)*left*left*left;
    }
}

class LayerWindow : Form
{
    [DllImport("user32.dll",EntryPoint="LoadCursorW")] static extern IntPtr LoadCursor(IntPtr instance,IntPtr name);
    public static readonly Cursor LinkCursor=new Cursor(LoadCursor(IntPtr.Zero,(IntPtr)32649)); // IDC_HAND，跟随系统指针方案。

    [StructLayout(LayoutKind.Sequential)]
    struct Blend { public byte op,flags,opacity,alpha; }
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd,IntPtr dst,ref Point pos,ref Size size,
        IntPtr src,ref Point origin,int key,ref Blend blend,int flags);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr h);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc,IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr h);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc,int[] info,uint usage,out IntPtr bits,IntPtr section,uint offset);
    protected override CreateParams CreateParams {
        get { var cp=base.CreateParams; cp.ExStyle|=0x80000|0x80|0x08000000; return cp; }
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    readonly IntPtr dc;
    IntPtr dib,old;
    public Bitmap canvas { get; private set; }
    public Graphics drawing { get; private set; }

    public LayerWindow(Size size)
    {
        FormBorderStyle=FormBorderStyle.None;
        StartPosition=FormStartPosition.Manual;
        ShowInTaskbar=false;
        TopMost=true;
        AutoScaleMode=AutoScaleMode.None;
        dc=CreateCompatibleDC(IntPtr.Zero);
        ResizeSurface(size);
    }
    void ReleaseSurface()
    {
        drawing.Dispose(); canvas.Dispose();
        SelectObject(dc,old); DeleteObject(dib);
    }
    protected void ResizeSurface(Size size)
    {
        if (canvas!=null) ReleaseSurface();
        Size=size;
        // 顶向下的 32 位位图保留预乘透明度，同一过渡的各帧复用像素内存。
        IntPtr pixels;
        int[] header={40,Width,-Height,(32<<16)|1,0,0,0,0,0,0};
        dib=CreateDIBSection(dc,header,0,out pixels,IntPtr.Zero,0);
        old=SelectObject(dc,dib);
        canvas=new Bitmap(Width,Height,Width*4,System.Drawing.Imaging.PixelFormat.Format32bppPArgb,pixels);
        drawing=Graphics.FromImage(canvas);
        drawing.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        drawing.InterpolationMode=System.Drawing.Drawing2D.InterpolationMode.Bilinear;
    }
    public void Present()
    {
        drawing.Flush();
        var pos=Location; var size=Size; var pt=Point.Empty;
        var blend=new Blend { opacity=255,alpha=1 };
        UpdateLayeredWindow(Handle,IntPtr.Zero,ref pos,ref size,dc,ref pt,0,ref blend,2);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed) {
            ReleaseSurface(); DeleteDC(dc);
        }
        base.Dispose(disposing);
    }
}

static class QuotaLabel
{
    public static string Text(double percent,bool fixedDecimals)
    {
        return percent.ToString(fixedDecimals?"0.00":"0.##",CultureInfo.InvariantCulture)+"%";
    }

    static float Ascent(Font font)
    {
        var family=font.FontFamily;
        return font.Size*family.GetCellAscent(font.Style)/family.GetEmHeight(font.Style);
    }

    public static float Draw(Graphics g,string text,Font major,Font minor,Brush normal,Brush muted,float x,float baseline,StringAlignment align=StringAlignment.Near)
    {
        int split=text.IndexOf('.');
        if (split<0) split=text.Length-1;
        string whole=text.Substring(0,split),suffix=text.Substring(split);
        using (var fmt=StringFormat.GenericTypographic) {
            float width=g.MeasureString(whole,major,PointF.Empty,fmt).Width;
            if (align!=StringAlignment.Near) {
                float total=width+g.MeasureString(suffix,minor,PointF.Empty,fmt).Width;
                x-=align==StringAlignment.Center?total/2:total;
            }
            g.DrawString(whole,major,normal,x,baseline-Ascent(major),fmt);
            g.DrawString(suffix,minor,muted,x+width,baseline-Ascent(minor),fmt);
            return x;
        }
    }
}

sealed class UsageBall : LayerWindow
{
    const int Diameter=60; // 标准尺寸，单位为逻辑像素。
    readonly Action open;
    public Action<int,Rectangle> ScaleChanged;
    float scale;
    Point origin, press;
    bool dragged;
    Glide focus;
    double remaining=-2,rate=-1;
    bool showPercent=true, showRate=true, animateWaves=true,estimated;
    readonly Timer motion=new Timer { Interval=80 };
    readonly System.Drawing.Drawing2D.GraphicsPath disk=new System.Drawing.Drawing2D.GraphicsPath();
    const int Samples=25;
    const double NominalRate=20;
    // 实时均速色阶依次对应 0、5、10、15、20 %/h。
    static readonly Color rateStart=Color.FromArgb(0,133,133); // #008585
    static readonly Color[] lightRates={
        rateStart,Color.FromArgb(30,155,123),Color.FromArgb(224,114,42),
        Color.FromArgb(208,103,53),Color.FromArgb(201,62,70)
    };
    static readonly Color[] darkRates={
        Color.FromArgb(0,153,153),Color.FromArgb(32,168,133),lightRates[2],
        lightRates[3],Color.FromArgb(230,93,101)
    };
    bool darkMode;
    static readonly Color quotaRing=Color.FromArgb(87,182,179);
    readonly PointF[] wave=new PointF[Samples+2];
    readonly PointF[] basis=new PointF[3*Samples];
    double waveLevel,waveSpeed,phase;
    long lastFrame;
    readonly SolidBrush[] water={ new SolidBrush(Color.FromArgb(6,23,26)), new SolidBrush(Color.Empty),
        new SolidBrush(Color.Empty), new SolidBrush(Color.Empty) };
    Bitmap face,overlay;
    float overlayFocus;

    public UsageBall(float dpi,Action expand) : base(new Size((int)Math.Round(Diameter*dpi),(int)Math.Round(Diameter*dpi)))
    {
        scale=Width/52f; open=expand;
        Cursor=LayerWindow.LinkCursor;
        AllocateLayers();
        disk.AddEllipse(4,4,44,44);
        // sin(x + φ) = sin(x) cos(φ) + cos(x) sin(φ)，各采样点的空间分量保持不变。
        for (int i=0;i<Samples;i++) {
            wave[i].X=4+44*i/(Samples-1f);
            for (int k=0;k<3;k++) {
                double angle=i*(.22+.04*k)+k*2.1;
                basis[k*Samples+i]=new PointF((float)(2.2*Math.Sin(angle)),(float)(2.2*Math.Cos(angle)));
            }
        }
        wave[Samples]=new PointF(48,48); wave[Samples+1]=new PointF(4,48);
        motion.Tick+=delegate {
            if (focus.Moving) { focus.Step(); Schedule(); }
            Render();
        };
    }

    void AllocateLayers()
    {
        face=new Bitmap(Width,Height,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        overlay=new Bitmap(Width,Height,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
    }

    public void ResizeBall(float factor,Rectangle anchor)
    {
        int side=(int)Math.Round(Diameter*factor);
        Point cursor=Cursor.Position;
        Point pos=Capture
            ? new Point(cursor.X-(press.X-origin.X)*side/Width,cursor.Y-(press.Y-origin.Y)*side/Height)
            : new Point(anchor.X+(anchor.Width-side)/2,anchor.Y+(anchor.Height-side)/2);
        if (canvas.Width!=side) {
            ResizeSurface(new Size(side,side));
            scale=side/52f;
            face.Dispose(); overlay.Dispose();
            AllocateLayers();
            MakeFace();
        }
        MoveTo(pos);
        if (Capture) { press=cursor; origin=Location; }
        Render();
    }
    protected override void WndProc(ref Message msg)
    {
        if (msg.Msg==FloatingWindow.DpiChangedMessage) {
            if (Visible && ScaleChanged!=null) ScaleChanged(msg.WParam.ToInt32()&65535,FloatingWindow.SuggestedBounds(msg.LParam));
            return;
        }
        base.WndProc(ref msg);
    }
    static string RateText(double rate)
    {
        if (rate<0) return "—";
        if (rate==0) return "0";
        if (rate<.01) return "<.01";
        if (rate>=1000) return (rate/1000).ToString("0.#")+"k";
        return rate.ToString(rate<10 ? "0.##" : rate<100 ? "0.#" : "0");
    }

    public void SetDisplay(bool percent,bool displayRate,bool waves)
    {
        showPercent=percent;
        showRate=displayRate;
        if (animateWaves!=waves) lastFrame=0;
        animateWaves=waves;
        MakeFace();
        Render();
        Schedule();
    }

    void MakeFace()
    {
        overlayFocus=float.NaN;
        using (var g=Graphics.FromImage(face)) {
            g.Clear(Color.Transparent);
            if (!showPercent && !showRate) return;
            g.ScaleTransform(scale,scale);
            g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            string primary=showPercent ? (remaining<0 ? "—" : QuotaLabel.Text(remaining,estimated)) : RateText(rate);
            string secondary=showPercent ? RateText(rate)+"%/h" : "%/h";
            g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using(var digits=new Font("Segoe UI Semibold",primary.Length<=3?15:primary.Length<=5?13:11.5f,GraphicsUnit.Pixel))
            using(var unit=new Font("Segoe UI Semibold",secondary.Length<=6?9:8.5f,GraphicsUnit.Pixel))
            using(var fmt=new StringFormat { Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center })
            using(var shadow=new SolidBrush(Color.FromArgb(155,0,10,25))) {
                float y=!showRate || rate<0?26:20;
                if (showPercent || rate!=0) {
                    if (showPercent && remaining>=0) {
                        using(var grey=new SolidBrush(Color.FromArgb(209,233,233)))
                        using(var part=new Font("Segoe UI Semibold",digits.Size*.77f,GraphicsUnit.Pixel)) {
                            float baseline=y+digits.Size*.35f;
                            QuotaLabel.Draw(g,primary,digits,part,shadow,shadow,26,baseline+1,StringAlignment.Center);
                            QuotaLabel.Draw(g,primary,digits,part,Brushes.White,grey,26,baseline,StringAlignment.Center);
                        }
                    } else {
                        g.DrawString(primary,digits,shadow,new PointF(26,y+1),fmt);
                        g.DrawString(primary,digits,Brushes.White,new PointF(26,y),fmt);
                    }
                }
                if (!showRate) return;
                if (rate>0) {
                    g.DrawString(secondary,unit,shadow,new PointF(26,34.5f),fmt);
                    g.DrawString(secondary,unit,Brushes.White,new PointF(26,33.5f),fmt);
                } else if (rate==0) {
                    g.TranslateTransform(26,showPercent?34:26);
                    g.RotateTransform(45);
                    int r=showPercent?3:6;
                    using(var fill=new SolidBrush(Color.FromArgb(127,162,164))) g.FillRectangle(fill,-r,-r,2*r,2*r);
                }
            }
        }
    }

    static Color Mix(Color a,Color b,double t)
    {
        return Color.FromArgb((int)Math.Round(a.R+(b.R-a.R)*t),
            (int)Math.Round(a.G+(b.G-a.G)*t),(int)Math.Round(a.B+(b.B-a.B)*t));
    }

    public static Color BarColor(double speed,bool dark)
    {
        var palette=dark?darkRates:lightRates;
        double pos=Math.Min(1,speed/NominalRate)*(palette.Length-1);
        int index=Math.Min((int)pos,palette.Length-2);
        return Mix(palette[index],palette[index+1],pos-index);
    }
    public static Color RateInk(Color bar,bool dark)
    {
        return dark?Mix(bar,Color.White,.30):Mix(bar,Color.Black,.27);
    }
    public void SetColors(bool dark)
    {
        darkMode=dark;
        SetWaveRate(rate);
        overlayFocus=float.NaN;
        if (Visible) Render();
    }
    void SetWaveRate(double speed)
    {
        if (speed<=0 || rate<=0) lastFrame=0;
        if (speed<=0) return;
        double t=Math.Min(1,speed/NominalRate);
        // 15%/h 至 20%/h 水位从 90% 升至 95%，主要通过波速区分。
        double high=Math.Max(0,(t-.75)*4);
        double extra=speed>NominalRate?1-Math.Exp(-(speed-NominalRate)/6):0;
        waveLevel=46-40*(.90*Math.Min(1,speed/15)+.05*high+.01*extra);
        waveSpeed=.4+1.6*t+.4*high+.2*extra;
        Color baseColor=BarColor(speed,darkMode);
        water[1].Color=baseColor;
        water[2].Color=Mix(baseColor,water[0].Color,.23);
        water[3].Color=Mix(baseColor,water[0].Color,.47);
    }

    void DrawWaves()
    {
        if (animateWaves) {
            long now=System.Diagnostics.Stopwatch.GetTimestamp();
            if (lastFrame!=0) {
                double dt=(now-lastFrame)/(double)System.Diagnostics.Stopwatch.Frequency;
                phase=(phase+dt*waveSpeed*2*Math.PI)%(200*Math.PI);
            }
            lastFrame=now;
        }
        drawing.SetClip(disk);
        for (int k=0;k<3;k++) {
            double angle=phase*(k==0?.24:k==1?-.31:.38);
            float sin=(float)Math.Sin(angle),cos=(float)Math.Cos(angle);
            float level=(float)waveLevel+2.15f*k;
            for (int i=0;i<Samples;i++) {
                var p=basis[k*Samples+i];
                wave[i].Y=Math.Min(48,level+p.X*cos+p.Y*sin);
            }
            drawing.FillPolygon(water[k+1],wave);
        }
        drawing.ResetClip();
    }

    void MakeOverlay()
    {
        overlayFocus=focus.Value;
        using (var g=Graphics.FromImage(overlay)) {
            g.Clear(Color.Transparent);
            g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.ScaleTransform(scale,scale);
            float f=focus.Value, r=22.25f+f*(f<0?1.3f:.65f);
            using (var ring=new Pen(Color.FromArgb(33,59,62),3.5f+f*.7f)) {
                g.DrawEllipse(ring,26-r,26-r,2*r,2*r);
                ring.StartCap=ring.EndCap=System.Drawing.Drawing2D.LineCap.Round;
                ring.Color=f>=0?Mix(quotaRing,Color.White,.28*f):Mix(quotaRing,water[0].Color,-.2*f);
                if (remaining>=100) g.DrawEllipse(ring,26-r,26-r,2*r,2*r);
                else if (remaining>0) g.DrawArc(ring,26-r,26-r,2*r,2*r,-90,(float)(remaining*3.6));
            }
            g.ResetTransform();
            g.DrawImageUnscaled(face,0,0);
        }
    }

    void Render()
    {
        if (remaining==-2 || IsDisposed || Disposing) return;
        if (overlayFocus!=focus.Value) MakeOverlay();
        drawing.Clear(Color.Transparent);
        drawing.ScaleTransform(scale,scale);
        drawing.FillEllipse(water[0],4,4,44,44);
        if (rate>0) DrawWaves();
        drawing.ResetTransform();
        drawing.DrawImageUnscaled(overlay,0,0);
        if (Visible) Present();
    }

    public void RefreshValue(double left,double speed,bool estimate=false)
    {
        if (left==remaining && rate==speed && estimated==estimate) return;
        bool refreshFace=left!=remaining || estimated!=estimate || showRate;
        if (speed!=rate) SetWaveRate(speed);
        remaining=left; rate=speed; estimated=estimate;
        if (refreshFace) MakeFace();
        Render();
        Schedule();
    }
    void Schedule()
    {
        motion.Interval=focus.Moving ? 15 : 80;
        motion.Enabled=Visible && (focus.Moving || (animateWaves && rate>0));
    }
    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        if (!Capture) { focus.Set(1); Schedule(); }
    }
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (!Capture) { focus.Set(0); Schedule(); }
    }
    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Disposing || IsDisposed) return;
        if (!Visible) { focus.Set(0,true); lastFrame=0; }
        Schedule();
        if (Visible) Render();
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed) {
            motion.Dispose(); disk.Dispose(); face.Dispose(); overlay.Dispose();
            foreach (var brush in water) brush.Dispose();
        }
        base.Dispose(disposing);
    }

    public void MoveTo(Point pos)
    {
        var a=Screen.FromPoint(new Point(pos.X+Width/2,pos.Y+Height/2)).WorkingArea;
        Location=new Point(Math.Max(a.Left,Math.Min(a.Right-Width,pos.X)),Math.Max(a.Top,Math.Min(a.Bottom-Height,pos.Y)));
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button!=MouseButtons.Left) return;
        Capture=true; dragged=false; press=Cursor.Position; origin=Location;
        focus.Set(-1,true); Render(); Schedule();
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!Capture || e.Button!=MouseButtons.Left) return;
        int dx=Cursor.Position.X-press.X, dy=Cursor.Position.Y-press.Y;
        if (!dragged && Math.Max(Math.Abs(dx),Math.Abs(dy))<4*scale) return;
        if (!dragged) { dragged=true; focus.Set(1); Schedule(); }
        MoveTo(new Point(origin.X+dx,origin.Y+dy));
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button!=MouseButtons.Left) return;
        Capture=false;
        if (!dragged && ClientRectangle.Contains(e.Location)) {
            focus.Set(0,true); Render(); open();
        }
    }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture && Visible) {
            focus.Set(ClientRectangle.Contains(PointToClient(Cursor.Position))?1:0);
            Schedule();
        }
    }
}

class FloatingWindow : Form
{
    const string Caption="Codex 周额度";
    const string Forecast="预计可用",CurrentEstimate="维持当前速度",SingleEstimate="运行单个任务";
    const string LiveRate="实时均速",RateTotal=LiveRate+"合计";
    const string PreferencePath=@"Software\CodexMeter";
    const string Preferences=@"HKEY_CURRENT_USER\"+PreferencePath;
    const int RestoreMessage=0x8001;
    const int DefaultWidth=552, HeaderCenter=29, UsageBar=HeaderCenter*2;
    const int ColumnTop=UsageBar+2, ColumnCenter=ColumnTop+22, Start=ColumnTop+46;
    const int Step=38, MinName=148, MinShare=74, MinRate=96;
    const int MinPanel=MinName+MinShare+2*MinRate+8;
    int widthDip=DefaultWidth, preferredWidth=DefaultWidth, maxRows=8, screenRows=8, shareWidth=88, rateWidth=112, lifetimeWidth=112;
    int VisibleCount { get { return Math.Max(1,Math.Min(Math.Min(maxRows,screenRows),rows.Count)); } }
    int lifetimeLeft { get { return widthDip-8-lifetimeWidth; } }
    int rateLeft { get { return lifetimeLeft-rateWidth; } }
    int shareLeft { get { return rateLeft-shareWidth; } }
    int barLeft { get { return widthDip-137; } }
    bool compactNameHeader { get { return shareLeft<180; } }
    int sortWidth { get { return compactNameHeader ? 50 : 64; } }
    int sortLeft { get { return shareLeft-sortWidth-8; } }
    int grip, dragging, startShare, startRate, startLifetime, startRows, startWidth;
    float thumbGrab;
    float ThumbHeight { get { return Math.Max(14,Step*visible*visible/(float)rows.Count); } }
    float ThumbTop { get { return Start+(Step*visible-ThumbHeight)*scroll.Value/(rows.Count-visible); } }
    Rectangle startBounds, workArea;
    Point dragOrigin;
    float scale;
    int sizeMode,ballSize;
    static readonly float[] ballZoom={2f,1.5f,1f,.75f};
    float BallScale { get { return scale*ballZoom[ballSize]; } }
    bool scaling;
    Font body, small, number, compactNumber, title, value, durationFont, shortDuration;
    enum Theme { SystemDefault, Light, Dark }
    Theme theme;
    bool darkMode,forecastTip;
    Color ink,muted,accent,durationInk,green,faint,edge,track,barTrack,rule,shareBar,weekBar,lifetimeBar,totalInk;
    readonly ToolStripLabel credit=new ToolStripLabel("By Yjiae") { Padding=new Padding(0,3,0,3) };

    sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        readonly FloatingWindow panel;
        public DarkMenuRenderer(FloatingWindow panel) { this.panel=panel; RoundedEdges=false; }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            e.Graphics.Clear(panel.BackColor);
        }
        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }
        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using(var pen=new Pen(panel.edge))
                e.Graphics.DrawRectangle(pen,0,0,e.ToolStrip.Width-1,e.ToolStrip.Height-1);
        }
        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected && !e.Item.Pressed) return;
            using(var brush=new SolidBrush(panel.track))
                e.Graphics.FillRectangle(brush,2,0,e.Item.Width-4,e.Item.Height);
        }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor=e.Item is ToolStripLabel || !e.Item.Enabled ? panel.muted : panel.ink;
            base.OnRenderItemText(e);
        }
        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor=panel.muted;
            base.OnRenderArrow(e);
        }
        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var r=e.ImageRectangle;
            using(var pen=new Pen(panel.accent,Math.Max(1.6f,r.Height*.13f))) {
                int x=r.Left+r.Width/2,y=r.Top+r.Height/2;
                e.Graphics.DrawLine(pen,x-r.Width/3,y,x-r.Width/10,y+r.Height/4);
                e.Graphics.DrawLine(pen,x-r.Width/10,y+r.Height/4,x+r.Width/3,y-r.Height/4);
            }
        }
        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y=e.Item.Height/2;
            using(var pen=new Pen(panel.edge)) e.Graphics.DrawLine(pen,6,y,e.Item.Width-6,y);
        }
    }

    ToolStripMenuItem ThemeMenu()
    {
        theme=(Theme)Math.Max(0,Math.Min(2,Registry.GetValue(Preferences,"Theme",null) as int? ?? 0));
        var themes=new ToolStripMenuItem("界面主题");
        foreach(string name in new[]{"跟随系统","浅色模式","深色模式"}) {
            Theme mode=(Theme)themes.DropDownItems.Count;
            var item=new ToolStripMenuItem(name) { Checked=theme==mode };
            item.Click+=delegate {
                if (theme==mode) return;
                theme=mode;
                foreach(ToolStripMenuItem option in themes.DropDownItems) option.Checked=option==item;
                SaveSetting("Theme",(int)theme);
                ApplyTheme();
            };
            themes.DropDownItems.Add(item);
        }
        return themes;
    }

    void ApplyTheme()
    {
        const string personalize=@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        bool useDark=theme==Theme.Dark || (theme==Theme.SystemDefault &&
            Equals(Registry.GetValue(personalize,"AppsUseLightTheme",1),0));
        if (!ink.IsEmpty && useDark==darkMode) return;
        darkMode=useDark;
        BackColor=useDark?Color.FromArgb(21,29,32):Color.White;
        ink=useDark?Color.FromArgb(232,241,241):Color.FromArgb(27,39,41);
        muted=useDark?Color.FromArgb(163,184,186):Color.FromArgb(89,108,110);
        accent=useDark?Color.FromArgb(74,189,189):Color.FromArgb(0,126,126);
        green=UsageBall.BarColor(0,useDark);
        faint=useDark?Color.FromArgb(32,48,51):Color.FromArgb(239,247,247);
        edge=useDark?Color.FromArgb(56,79,82):Color.FromArgb(211,225,225);
        track=useDark?Color.FromArgb(44,62,64):Color.FromArgb(227,238,238);
        rule=useDark?Color.FromArgb(43,62,65):Color.FromArgb(225,235,235);
        durationInk=useDark?Color.FromArgb(123,182,255):Color.FromArgb(42,104,209);
        barTrack=useDark?track:Color.FromArgb(233,239,245);
        weekBar=useDark?Color.FromArgb(171,153,232):Color.FromArgb(137,120,204);
        shareBar=useDark?Color.FromArgb(117,165,232):Color.FromArgb(80,137,223);
        foreach (var r in rows) if (r.PerHour>0) r.RateBar=UsageBall.BarColor(r.PerHour,useDark);
        lifetimeBar=useDark?Color.FromArgb(148,163,188):Color.FromArgb(115,130,156);
        UpdateRateInk();
        if (ball!=null) ball.SetColors(useDark);
        ForeColor=ink;
        credit.ForeColor=muted;
        menu.BackColor=BackColor;
        menu.ForeColor=ink;
        if (useDark) menu.Renderer=new DarkMenuRenderer(this);
        else menu.RenderMode=ToolStripRenderMode.ManagerRenderMode;
        tip.BackColor=useDark?faint:SystemColors.Info;
        tip.ForeColor=useDark?ink:SystemColors.InfoText;
        tip.OwnerDraw=forecastTip || useDark;
        if (details!=null) ShowDetails();
        Invalidate();
    }

    readonly ToolTip tip=new ToolTip { ShowAlways=true, InitialDelay=350, ReshowDelay=60, AutoPopDelay=15000 };
    readonly Timer timer=new Timer();
    readonly NotifyIcon tray=new NotifyIcon();
    readonly ToolStripMenuItem ballWhenHidden,realtime,fiveDay;
    readonly ContextMenuStrip menu=new ContextMenuStrip();
    readonly Meter meter;
    readonly UsageBall ball;
    readonly Timer hoverDelay=new Timer { Interval=320 };
    LayerWindow details;
    Bitmap mark;
    Rectangle? expandedAt;
    readonly string startup=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup),"CodexMeter.lnk");
    List<Row> rows=new List<Row>(), previous=new List<Row>();
    int offset, hover=-1, pressed=-1, lastButton, visible=8;
    readonly Timer feedback=new Timer { Interval=15 };
    Glide glow, rowTop, rowLight, tab, sortHover, scroll;
    bool byTime,switching,capturing,restoring,exiting;
    bool estimated;
    double used,weekSeconds,peakRate,peakLifetime,activeRate,forecastRate,singleRate;
    string activeRateText="—",paintedLive,paintedFiveDay;
    long reset;
    string note="正在读取本周用量…";
    internal const int DpiChangedMessage=0x02E0;
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr handle);
    [DllImport("user32.dll",EntryPoint="LoadImageW")] static extern IntPtr LoadImage(IntPtr module,IntPtr name,uint type,int width,int height,uint flags);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern IntPtr FindWindow(string type, string caption);

    static void EnableDpi()
    {
        try {
            if (SetProcessDpiAwarenessContext(new IntPtr(-4)) || SetProcessDpiAwarenessContext(new IntPtr(-3))) return;
        } catch (EntryPointNotFoundException) {}
        SetProcessDPIAware();
    }
    static int WindowDpi(Form window)
    {
        try { return (int)GetDpiForWindow(window.Handle); }
        catch (EntryPointNotFoundException) { using(var g=window.CreateGraphics()) return (int)g.DpiX; }
    }
    internal static Rectangle SuggestedBounds(IntPtr p)
    {
        return Rectangle.FromLTRB(Marshal.ReadInt32(p),Marshal.ReadInt32(p,4),Marshal.ReadInt32(p,8),Marshal.ReadInt32(p,12));
    }

    [STAThread]
    public static void Main(string[] args)
    {
        bool onLogin=args.Contains("--startup"),compact=args.Contains("--ball");
        bool first;
        using (var single=new System.Threading.Mutex(true,@"Local\CodexWeeklyMeter",out first)) {
            if (!first) {
                if (onLogin || compact) return;
                IntPtr window=FindWindow(null,Caption);
                if (window!=IntPtr.Zero) SendMessage(window,RestoreMessage,IntPtr.Zero,IntPtr.Zero);
                return;
            }
            EnableDpi();
            Application.EnableVisualStyles();
            var home=Environment.GetEnvironmentVariable("CODEX_HOME") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".codex");
            using (var app=new FloatingWindow(home)) {
                app.FormClosed+=delegate { Application.ExitThread(); };
                app.StartMonitor(onLogin,compact);
                Application.Run();
            }
        }
    }

    static int EstimateModes()
    {
        var saved=Registry.GetValue(Preferences,"EstimateModes",null) as int?;
        if (saved.HasValue) return saved.Value;
        var legacy=Registry.GetValue(Preferences,"RealtimeEstimate",null) as int?;
        if (!legacy.HasValue) return 3;
        return legacy.Value==1?1:2;
    }

    void InitializeStartup()
    {
        using(var key=Registry.CurrentUser.OpenSubKey(PreferencePath)) {
            if (key!=null && key.ValueCount>0) return;
        }
        SaveSetting("BallOnMinimize",1);
        if (!File.Exists(startup)) SetStartup(true);
    }

    public void StartMonitor(bool onLogin,bool compact)
    {
        if (compact && StartupArguments()=="--ball") onLogin=true;
        if (onLogin && tray.Visible) MinimizePanel();
        else if (compact && !onLogin) ToBall();
        else {
            Show();
            if (!onLogin) InitializeStartup();
        }
        BeginInvoke(new Action(async delegate { await Poll(); }));
    }

    public FloatingWindow(string home)
    {
        meter=new Meter(home);
        Text=Caption;
        Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        tray.Icon=Icon;
        tray.Text=Caption;
        var expand=menu.Items.Add("显示面板",null,delegate { RestorePanel(); });
        var settings=new ToolStripMenuItem("设置");
        menu.Items.Add(settings);
        int modes=EstimateModes();
        realtime=new ToolStripMenuItem(CurrentEstimate) { CheckOnClick=true, Checked=(modes&1)!=0 };
        fiveDay=new ToolStripMenuItem(SingleEstimate) { CheckOnClick=true, Checked=(modes&2)!=0 };
        realtime.ToolTipText="按当前消耗趋势估算剩余额度可用时长，空闲时显示“—”。";
        fiveDay.ToolTipText="按近 5 天的单任务平均消耗速度估算可用时长，空闲时也显示。";
        EventHandler estimatesChanged=delegate {
            SaveSetting("EstimateModes",(realtime.Checked?1:0)|(fiveDay.Checked?2:0));
            if (hover==0) HoverAt(0,true);
            Invalidate();
            if (tray.Visible || ball.Visible) UpdateTray();
        };
        realtime.Click+=estimatesChanged;
        fiveDay.Click+=estimatesChanged;
        var percent=Option("显示剩余额度","ShowBallPercent");
        percent.ToolTipText="在悬浮球中显示本周剩余额度的百分比。";
        var displayRate=Option("显示"+LiveRate,"ShowBallRate");
        displayRate.ToolTipText="在悬浮球中显示运行中对话的"+RateTotal+"。关闭后，波浪水位仍随消耗速度变化。";
        var waves=Option("悬浮球波浪动画","AnimateWaves");
        waves.ToolTipText=RateTotal+"越高，水位越高、波浪越快、颜色越红。15%/h 对应 90% 水位，20%/h 对应 95%。关闭动画后水位和颜色仍会更新。";
        var keep=Option("收进托盘","KeepInTray");
        keep.ToolTipText="勾选后，开机自启、最小化或点 × 时收起主面板。\n取消勾选后，开机自启显示主面板，点 × 退出程序。";
        ballWhenHidden=Option("收起时显示悬浮球","BallOnMinimize");
        ballWhenHidden.ToolTipText="收进托盘时同时显示悬浮球。取消勾选后仅显示托盘图标。";
        ballWhenHidden.Click+=delegate {
            if (!Visible && tray.Visible) MinimizePanel();
        };
        tray.Visible=ballWhenHidden.Available=keep.Checked;
        keep.Click+=delegate {
            if (!keep.Checked && !Visible && !ball.Visible) RestorePanel();
            tray.Visible=ballWhenHidden.Available=keep.Checked;
            if (tray.Visible) UpdateTray();
        };
        sizeMode=Math.Max(0,Math.Min(2,Registry.GetValue(Preferences,"InterfaceSize",null) as int? ?? 1));
        var sizes=SizeMenu("界面大小","InterfaceSize",sizeMode,new[]{"紧凑","标准","舒适"},index=>{
            sizeMode=index;
            Form source=ball.Visible?(Form)ball:this;
            ApplyScale(WindowDpi(source),source.Bounds,ball.Visible);
        });
        ballSize=Math.Max(0,Math.Min(3,Registry.GetValue(Preferences,"BallSize",null) as int? ?? 2));
        var ballSizes=SizeMenu("悬浮球大小","BallSize",ballSize,new[]{"大","中","小","极小"},index=>{
            ballSize=index;
            ball.ResizeBall(BallScale,ball.Bounds);
        });
        var autostart=new ToolStripMenuItem("开机自启");
        autostart.Click+=delegate { SetStartup(!autostart.Checked); };
        settings.DropDownItems.AddRange(new ToolStripItem[] {
            realtime,fiveDay,new ToolStripSeparator(),sizes,ballSizes,ThemeMenu(),percent,displayRate,waves,new ToolStripSeparator(),
            keep,ballWhenHidden,autostart
        });
        settings.DropDownOpening+=delegate { autostart.Checked=StartupArguments()!=null; };
        menu.Items.Add("退出",null,delegate { exiting=true; Close(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(credit);
        menu.Opening+=delegate { expand.Visible=!Visible; };
        tray.ContextMenuStrip=ContextMenuStrip=menu;
        tray.MouseClick+=delegate(object sender,MouseEventArgs e) {
            if (e.Button==MouseButtons.Left) RestorePanel();
        };
        FormBorderStyle=FormBorderStyle.None;
        StartPosition=FormStartPosition.Manual;
        ApplyTheme();
        DoubleBuffered=TopMost=true;
        AutoScaleMode=AutoScaleMode.None;
        var area=Screen.PrimaryScreen.WorkingArea;
        LoadScale(ScaleFor(WindowDpi(this),area));
        ball=new UsageBall(BallScale,RestorePanel) { ContextMenuStrip=menu };
        ball.SetColors(darkMode);
        ball.ScaleChanged=(dpi,bounds)=>ApplyScale(dpi,bounds,true);
        EventHandler displayChanged=delegate { ball.SetDisplay(percent.Checked,displayRate.Checked,waves.Checked); };
        percent.Click+=displayChanged;
        displayRate.Click+=displayChanged;
        waves.Click+=displayChanged;
        ball.SetDisplay(percent.Checked,displayRate.Checked,waves.Checked);
        tip.Popup+=delegate(object sender,PopupEventArgs e) {
            if (forecastTip) e.ToolTipSize=new Size(P(282),P(60+EstimateOffset));
            else if (darkMode) {
                var size=TextRenderer.MeasureText(tip.GetToolTip(this),body,new Size(P(450),0),
                    TextFormatFlags.NoPrefix|TextFormatFlags.WordBreak);
                e.ToolTipSize=new Size(size.Width+P(16),size.Height+P(12));
            }
        };
        tip.Draw+=delegate(object sender,DrawToolTipEventArgs e) {
            e.Graphics.Clear(tip.BackColor);
            using(var outline=new Pen(darkMode?edge:SystemColors.InfoText))
                e.Graphics.DrawRectangle(outline,0,0,e.Bounds.Width-1,e.Bounds.Height-1);
            if (!forecastTip) {
                var rect=Rectangle.Inflate(e.Bounds,-P(8),-P(6));
                TextRenderer.DrawText(e.Graphics,e.ToolTipText,body,rect,ink,TextFormatFlags.NoPrefix|TextFormatFlags.WordBreak);
                return;
            }
            e.Graphics.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using(var dark=new SolidBrush(ink))
            using(var grey=new SolidBrush(muted)) {
                DrawEstimates(e.Graphics,dark,10,8);
                e.Graphics.DrawString(Local(reset).ToString("MM/dd HH:mm")+" 重置",body,grey,P(10),P(32+EstimateOffset));
            }
        };
        hoverDelay.Tick+=delegate { ShowDetails(); };
        ball.MouseEnter+=delegate { if (!ball.Capture) hoverDelay.Start(); };
        ball.MouseLeave+=delegate { HideDetails(); };
        ball.MouseDown+=delegate { HideDetails(); };
        ball.VisibleChanged+=delegate { if (!ball.Visible) HideDetails(); };
        menu.Opening+=delegate { HideDetails(); };
        FitPanel(area,true);
        Location=new Point(Math.Max(area.Left,area.Right-Width-P(22)),Math.Min(area.Bottom-Height,area.Top+P(46)));
        ball.MoveTo(new Point(area.Right-ball.Width-P(16),area.Top+area.Height/3));
        Resize+=delegate {
            if (scaling) return;
            if (WindowState==FormWindowState.Minimized && Visible && tray.Visible && !restoring) MinimizePanel();
            if (WindowState==FormWindowState.Normal && visible!=VisibleCount) SortRows();
        };
        ResizeEnd+=delegate {
            if (Visible && WindowState==FormWindowState.Normal) ApplyScale(WindowDpi(this),Bounds,false);
        };
        feedback.Tick+=delegate { StepFeedback(); };
        timer.Tick+=async delegate { await Poll(); };
        FormClosing+=delegate(object sender,FormClosingEventArgs e) {
            if (!exiting && tray.Visible && Visible && e.CloseReason==CloseReason.UserClosing) {
                e.Cancel=true;
                MinimizePanel();
            }
        };
        FormClosed+=delegate {
            HideDetails();
            tray.Visible=false; tray.Dispose(); ball.Dispose(); menu.Dispose();
            hoverDelay.Dispose();
            timer.Dispose(); feedback.Dispose(); tip.Dispose();
            DisposeScale();
        };
    }
    float ScaleFor(int dpi,Rectangle area)
    {
        // 相对标准界面的紧凑和舒适缩放比例。
        float zoom=sizeMode==0?48f/52:sizeMode==2?60f/52:1;
        return Math.Min(dpi/96f*zoom,Math.Min(area.Width/(float)MinPanel,area.Height/(float)(Start+Step+10)));
    }
    void DisposeScale()
    {
        mark.Dispose();
        foreach (var f in new[]{body,small,number,compactNumber,title,value,durationFont,shortDuration}) f.Dispose();
    }
    void LoadScale(float factor)
    {
        if (mark!=null) DisposeScale();
        scale=factor;
        body=Face("Microsoft YaHei UI",13,false);
        small=Face("Microsoft YaHei UI",12,false);
        number=Face("Segoe UI",14,false);
        compactNumber=Face("Segoe UI",11,false);
        title=Face("Microsoft YaHei UI",13,false);
        value=Face("Segoe UI Semibold",20,false);
        durationFont=Face("Segoe UI",13,true);
        shortDuration=Face("Segoe UI",11,true);
        menu.Font=body;
        int side=P(22);
        IntPtr h=LoadImage(Marshal.GetHINSTANCE(typeof(FloatingWindow).Module),new IntPtr(32512),1,side,side,0);
        if (h==IntPtr.Zero) mark=Icon.ToBitmap();
        else {
            try { mark=Icon.FromHandle(h).ToBitmap(); }
            finally { DestroyIcon(h); }
        }
    }
    void ApplyScale(int dpi,Rectangle target,bool fromBall)
    {
        if (scaling || switching || ball==null || IsDisposed || Disposing) return;
        var area=Screen.FromRectangle(target).WorkingArea;
        float factor=ScaleFor(dpi,area);
        if (factor==scale && area.Contains(target)) {
            FitPanel(area);
            return;
        }
        scaling=true;
        try {
            if (dragging!=0) Capture=false;
            HideDetails();
            ClearFeedback();
            if (factor!=scale) LoadScale(factor);
            ball.ResizeBall(BallScale,fromBall?target:ball.Bounds);
            FitPanel(area,true);
            int right=fromBall?ball.Right:target.Right,top=fromBall?ball.Top:target.Top;
            Location=new Point(Math.Max(area.Left,Math.Min(area.Right,right)-Width),
                Math.Max(area.Top,Math.Min(area.Bottom-Height,top)));
            expandedAt=null;
            Invalidate();
        } finally { scaling=false; }
    }

    static ToolStripMenuItem SizeMenu(string title,string key,int selected,string[] labels,Action<int> apply)
    {
        var sizes=new ToolStripMenuItem(title);
        foreach (string label in labels) {
            int index=sizes.DropDownItems.Count;
            var choice=new ToolStripMenuItem(label) { Checked=selected==index };
            choice.Click+=delegate {
                if (choice.Checked) return;
                foreach (ToolStripMenuItem item in sizes.DropDownItems) item.Checked=item==choice;
                SaveSetting(key,index);
                apply(index);
            };
            sizes.DropDownItems.Add(choice);
        }
        return sizes;
    }
    static void SaveSetting(string key,int value)
    {
        try { Registry.SetValue(Preferences,key,value); }
        catch (Exception ex) { MessageBox.Show("本次设置已生效，但无法保存。\n"+ex.Message,Caption); }
    }
    static ToolStripMenuItem Option(string label,string key)
    {
        var item=new ToolStripMenuItem(label) {
            CheckOnClick=true, Checked=!Equals(Registry.GetValue(Preferences,key,1),0)
        };
        item.Click+=delegate { SaveSetting(key,item.Checked?1:0); };
        return item;
    }
    // IShellLinkW 的方法顺序由 Windows Shell 的 COM 接口定义。
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellLink
    {
        void GetPath([Out,MarshalAs(UnmanagedType.LPWStr)] StringBuilder path,int length,IntPtr data,int flags);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription(IntPtr text,int length);
        void SetDescription(IntPtr text);
        void GetWorkingDirectory(IntPtr path,int length);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string path);
        void GetArguments([Out,MarshalAs(UnmanagedType.LPWStr)] StringBuilder args,int length);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int cmd);
        void SetShowCmd(int cmd);
        void GetIconLocation(IntPtr file,int length,out int index);
        void SetIconLocation(IntPtr file,int index);
        void SetRelativePath(IntPtr path,int flags);
        void Resolve(IntPtr window,int flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    class ShellLink { }

    string StartupArguments()
    {
        if (!File.Exists(startup)) return null;
        try {
            var link=(IShellLink)new ShellLink();
            ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Load(startup,0);
            var buffer=new StringBuilder(1024);
            link.GetPath(buffer,buffer.Capacity,IntPtr.Zero,0);
            if (!String.Equals(buffer.ToString(),Application.ExecutablePath,StringComparison.OrdinalIgnoreCase)) return null;
            link.GetArguments(buffer,buffer.Capacity);
            return buffer.ToString();
        } catch (COMException) { return null; }
    }

    void SetStartup(bool enabled)
    {
        try {
            if (File.Exists(startup) && StartupArguments()==null)
                throw new IOException("启动文件夹已有同名快捷方式。");
            if (!enabled) {
                File.Delete(startup);
                return;
            }
            var link=(IShellLink)new ShellLink();
            link.SetPath(Application.ExecutablePath);
            link.SetArguments("--startup");
            link.SetWorkingDirectory(Application.StartupPath);
            ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Save(startup,true);
        } catch (Exception ex) {
            MessageBox.Show("无法更改开机自启。\n"+ex.Message,Caption,MessageBoxButtons.OK,MessageBoxIcon.Warning);
        }
    }
    bool HasQuota { get { return reset!=0 && !note.StartsWith("暂时"); } }
    double Remaining { get { return Math.Max(0,Math.Min(100,100-used)); } }
    bool BothEstimates { get { return realtime.Checked && fiveDay.Checked; } }
    bool ShowFiveDayLine { get { return fiveDay.Checked && (!realtime.Checked || Remaining>0); } }
    // 数字等宽空格为缺位留白，避免切换个位和十位时单位移动。
    static string Duration(int first,int second,bool days)
    {
        return String.Format(days?"{0,2}d{1,2}h":"{0,2}h{1,2}m",first,second).Replace(' ','\u2007');
    }
    string Estimate(bool live)
    {
        if (!(live?realtime:fiveDay).Checked) return null;
        if (!HasQuota) return "—";
        if (Remaining==0) return Duration(0,0,false);
        double rate=live?forecastRate:singleRate;
        if (rate<=0) return "—";
        double minutes=Remaining*60/rate;
        if (minutes*60>=reset-(DateTime.UtcNow-Meter.Epoch).TotalSeconds) return "至重置";
        if (minutes<1) return "<1m";
        int n=(int)Math.Round(minutes);
        if (minutes<72*60) return Duration(n/60,n%60,false);
        int hours=(int)Math.Round(minutes/60);
        return Duration(hours/24,hours%24,true);
    }
    string EstimateNote(bool live)
    {
        if (!live) return "（按近期趋势）";
        return Remaining<Meter.LowBalance?"（当前合计均速估算）":"（按实时趋势）";
    }
    string EstimateHint(bool live)
    {
        if (Remaining==0) return "本周额度已用尽";
        string time=Estimate(live);
        if (time=="—") {
            if (!live) return "近 5 天暂无有效用量";
            return rows.Any(r=>r.Active)?"暂无有效用量，无法估算可用时长":"暂无运行中的对话";
        }
        return Forecast+(time=="至重置"?"":" ")+time+EstimateNote(live);
    }
    string HeaderHint()
    {
        string text="";
        if (realtime.Checked) text+=EstimateHint(true)+"\n";
        if (ShowFiveDayLine) text+=EstimateHint(false)+"\n";
        return text+Local(reset).ToString("MM/dd HH:mm")+" 重置";
    }
    void UpdateTray(bool prepareBall=false)
    {
        bool valid=HasQuota;
        string approx=estimated?"≈":"";
        string text=valid ? String.Format("本周剩余 {0}  已用 {1}\n{2} 个运行中  "+RateTotal+" {3}%/h\n{4:MM/dd HH:mm} 重置",
            approx+QuotaLabel.Text(Remaining,estimated),approx+QuotaLabel.Text(used,estimated),
            rows.Count(r=>r.Active),activeRateText,Local(reset)) : Caption+"\n"+note;
        if (text.Length>63) text=text.Substring(0,text.LastIndexOf('\n'));
        if (tray.Text!=text) tray.Text=text;
        if (ball.Visible || prepareBall) ball.RefreshValue(valid?Remaining:-1,valid?activeRate:-1,valid && estimated);
        if (details!=null) ShowDetails();
    }
    void HideDetails()
    {
        hoverDelay.Stop();
        if (details!=null) { details.Close(); details=null; }
    }
    void ShowDetails()
    {
        hoverDelay.Stop();
        if (!ball.Visible || ball.Capture || menu.Visible || switching) return;
        var running=rows.Where(r=>r.Active).OrderByDescending(r=>r.PerHour).ToList();
        var area=Screen.FromControl(ball).WorkingArea;
        int capacity=Math.Max(1,((int)(area.Height/scale)-154-EstimateOffset)/26);
        int lines=Math.Min(Math.Min(9,capacity),running.Count);
        int h=!HasQuota?70:(lines==0?139:154+26*lines)+EstimateOffset;
        var size=new Size(P(312),P(h));
        if (details!=null && details.Size!=size) HideDetails();
        if (details==null) details=new LayerWindow(size);
        int x=Math.Max(area.Left,Math.Min(area.Right-size.Width,ball.Left+(ball.Width-size.Width)/2));
        int y=ball.Bottom+size.Height<=area.Bottom?ball.Bottom:ball.Top-size.Height;
        if (y<area.Top) {
            x=ball.Right+size.Width<=area.Right?ball.Right:ball.Left-size.Width;
            y=Math.Max(area.Top,Math.Min(area.Bottom-size.Height,ball.Top));
        }
        details.Location=new Point(x,y);
        PaintDetails(details,running);
        if (!details.Visible) details.Show();
        details.Present();
    }
    int EstimateOffset {
        get { return !realtime.Checked && !fiveDay.Checked ? -24 : BothEstimates && Remaining>0 ? 24 : 0; }
    }
    void DrawEstimates(Graphics g,Brush dark,int x,int y)
    {
        string live=Estimate(true),daily=ShowFiveDayLine?Estimate(false):null;
        if (live==null && daily==null) return;
        int valueX=P(x+59);
        float noteX=valueX+g.MeasureString("00h 00m",durationFont).Width;
        using(var timeInk=new SolidBrush(durationInk))
        using(var hint=new SolidBrush(muted)) {
            for (int i=0;i<2;i++) {
                string time=i==0?live:daily;
                if (time==null) continue;
                if (Remaining==0 || time=="—")
                    g.DrawString(EstimateHint(i==0),body,dark,P(x),P(y));
                else {
                    g.DrawString(Forecast,body,dark,P(x),P(y));
                    g.DrawString(time,durationFont,timeInk,valueX,P(y));
                    g.DrawString(EstimateNote(i==0),body,hint,noteX,P(y));
                }
                y+=24;
            }
        }
    }
    void DrawBallEstimates(Graphics g,Brush dark,Brush grey,StringFormat right)
    {
        if (!realtime.Checked && !fiveDay.Checked) return;
        if (Remaining==0) {
            g.DrawString("本周额度已用尽",body,dark,P(25),P(49));
            return;
        }
        int extra=BothEstimates?24:0;
        g.DrawString(Forecast,body,grey,P(25),P(49+extra/2));
        Fill(g,edge,95,54,1,10+extra,.5f);
        int y=49;
        using(var timeInk=new SolidBrush(durationInk)) {
            foreach(bool live in new[]{true,false}) {
                string time=Estimate(live);
                if (time==null) continue;
                g.DrawString(live?CurrentEstimate:SingleEstimate,body,grey,P(104),P(y));
                g.DrawString(time,durationFont,time=="—"?grey:timeInk,new PointF(P(287),P(y)),right);
                y+=24;
            }
        }
    }
    void PaintDetails(LayerWindow card,List<Row> running)
    {
        var g=card.drawing;
        g.Clear(Color.Transparent);
        g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        float h=card.Height/scale;
        for (int i=9;i>0;i--)
            Fill(g,Color.FromArgb(3+(9-i)*2,24,42,66),10-i,12-i,292+2*i,h-21+2*i,12+i);
        Fill(g,BackColor,10,9,292,h-21,12);
        using(var dark=new SolidBrush(ink))
        using(var grey=new SolidBrush(muted))
        using(var heading=Face("Microsoft YaHei UI",15,true))
        using(var line=new StringFormat { FormatFlags=StringFormatFlags.NoWrap, Trimming=StringTrimming.EllipsisCharacter })
        using(var right=new StringFormat { Alignment=StringAlignment.Far, FormatFlags=StringFormatFlags.NoWrap }) {
            if (!HasQuota) { g.DrawString(note,body,grey,P(25),P(24)); return; }
            g.DrawString("本周剩余",heading,dark,P(25),P(21));
            using(var part=Face("Microsoft YaHei UI",11,false)) {
                QuotaLabel.Draw(g,QuotaLabel.Text(Remaining,true),heading,part,dark,grey,P(95),P(36.5));
                float usedX=QuotaLabel.Draw(g,QuotaLabel.Text(used,true),heading,part,dark,grey,P(284),P(36.5),StringAlignment.Far);
                g.DrawString("已用",heading,dark,new PointF(usedX-P(5),P(21)),right);
            }
            int shift=EstimateOffset;
            DrawBallEstimates(g,dark,grey,right);
            int statusY=P(73+shift);
            if (running.Count>0) RunningDot(g,26,statusY+body.GetHeight(g)/2);
            g.DrawString(running.Count+" 个运行中",body,dark,P(running.Count>0?36:25),statusY);
            using(var total=new SolidBrush(totalInk))
                g.DrawString(RateTotal+" "+activeRateText+"%/h",body,total,new PointF(P(287),statusY),right);
            g.DrawString(Local(reset).ToString("MM/dd HH:mm")+" 重置",body,grey,P(25),P(97+shift));
            if (running.Count==0) return;
            using(var border=new Pen(edge,scale)) g.DrawLine(border,P(28),P(126+shift),P(284),P(126+shift));
            int y=138+shift;
            int lines=(int)Math.Round((h-154-shift)/26);
            int shown=running.Count>lines?lines-1:lines;
            using(var speed=new SolidBrush(muted))
            foreach (var r in running.Take(shown)) {
                g.DrawString(ShortName(r.Name),body,dark,new RectangleF(P(25),P(y),P(177),P(23)),line);
                speed.Color=r.PerHour>0?UsageBall.RateInk(r.RateBar,darkMode):muted;
                g.DrawString(Rate(r),body,speed,new RectangleF(P(199),P(y),P(88),P(23)),right);
                y+=26;
            }
            if (running.Count>shown) g.DrawString("另有 "+(running.Count-shown)+" 个对话正在运行",small,grey,P(25),P(y));
        }
    }
    void MinimizePanel()
    {
        if (!tray.Visible) WindowState=FormWindowState.Minimized;
        else if (ballWhenHidden.Checked) ToBall();
        else if (!switching) {
            ClearFeedback();
            Hide(); ball.Hide();
            UpdateTray();
        }
    }
    void ToBall() { SwitchView(true); }
    void RestorePanel() { SwitchView(false); }

    [DllImport("dwmapi.dll")] static extern int DwmFlush();
    async void SwitchView(bool compact)
    {
        if (switching) return;
        if (!Visible && !ball.Visible && !compact) ApplyScale(WindowDpi(this),Bounds,false);
        bool animate=compact ? Visible && WindowState==FormWindowState.Normal : ball.Visible;
        if (compact && Visible) {
            var panelBounds=WindowState==FormWindowState.Minimized ? RestoreBounds : Bounds;
            if (panelBounds!=expandedAt) ball.MoveTo(new Point(panelBounds.Right-ball.Width,panelBounds.Top));
        }
        if (!compact && ball.Visible) {
            var a=Screen.FromControl(ball).WorkingArea;
            FitPanel(a);
            var size=WindowState==FormWindowState.Minimized ? RestoreBounds.Size : Size;
            var origin=new Point(Math.Max(a.Left,Math.Min(a.Right-size.Width,ball.Right-size.Width)),
                Math.Max(a.Top,Math.Min(a.Bottom-size.Height,ball.Top)));
            Location=origin;
            expandedAt=new Rectangle(origin,size);
        }
        if (!animate || WindowState==FormWindowState.Minimized) { ShowView(compact); return; }

        switching=true;
        ClearFeedback();
        HideDetails();
        if (compact) UpdateTray(true);
        var bounds=Rectangle.Union(Bounds,ball.Bounds);
        using(var panel=new Bitmap(Width,Height,PixelFormat.Format32bppRgb))
        using(var overlay=new LayerWindow(bounds.Size) { Location=bounds.Location }) {
            try {
                capturing=true;
                DrawToBitmap(panel,ClientRectangle);
                capturing=false;
                var frame=Task.Run((Func<int>)DwmFlush);
                DrawTransition(overlay,panel,compact?0:1);
                overlay.Show(); overlay.Present();
                Hide(); ball.Hide();
                var watch=System.Diagnostics.Stopwatch.StartNew();
                double duration=compact?135:110; // 收起、展开的时长，单位为毫秒。
                // 绘制当前帧时等待下一次桌面刷新，不阻塞界面线程。
                while (true) {
                    int status=await frame;
                    if (IsDisposed || Disposing) return;
                    float time=(float)(watch.Elapsed.TotalMilliseconds/duration);
                    if (status!=0 || time>=1) break;
                    frame=Task.Run((Func<int>)DwmFlush);
                    DrawTransition(overlay,panel,compact ? time : 1-time);
                    overlay.Present();
                }
                ShowView(compact);
            } finally {
                switching=capturing=false;
            }
        }
    }
    void ShowView(bool compact)
    {
        if (compact) {
            Hide();
            ball.Show(); UpdateTray();
        } else {
            restoring=true;
            ball.Hide(); Show();
            WindowState=FormWindowState.Normal;
            restoring=false;
            Update(); Activate();
        }
    }

    static float Ease(float t,float start,float end)
    {
        float v=Math.Max(0,Math.Min(1,(t-start)/(end-start)));
        return v*v*(3-2*v);
    }
    static void DrawFaded(Graphics g,Bitmap source,RectangleF dest,float alpha)
    {
        if (alpha<=0) return;
        if (alpha>=1) { g.DrawImage(source,Rectangle.Round(dest)); return; }
        using (var options=new ImageAttributes()) {
            options.SetColorMatrix(new ColorMatrix { Matrix33=alpha });
            g.DrawImage(source,Rectangle.Round(dest),0,0,source.Width,source.Height,GraphicsUnit.Pixel,options);
        }
    }
    void DrawTransition(LayerWindow surface,Bitmap panel,float t)
    {
        var g=surface.drawing;
        g.Clear(Color.Transparent);
        if (t>=1) {
            g.DrawImageUnscaled(ball.canvas,ball.Left-surface.Left,ball.Top-surface.Top);
            return;
        }
        // 面板按钮中心和悬浮球中心使用同一个屏幕坐标系。
        float ax=P(barLeft+48), ay=P(HeaderCenter);
        float x=Left-surface.Left+ax, y=Top-surface.Top+ay;
        float k=Ease(t,.02f,.9f), size=1-k;
        x+=(ball.Left-surface.Left+ball.Width*.5f-x)*k;
        y+=(ball.Top-surface.Top+ball.Height*.5f-y)*k;
        float card=1-Ease(t,.35f,.84f);
        if (card>0) {
            float pad=23*k;
            using(var shape=Round((x-ax*size)/scale-pad,(y-ay*size)/scale-pad,
                Width*size/scale+pad*2,Height*size/scale+pad*2,13*size+pad))
            using(var bg=new SolidBrush(Color.FromArgb((int)(255*card),BackColor)))
            using(var pen=new Pen(Color.FromArgb((int)(255*card),edge),scale)) {
                g.FillPath(bg,shape);
                if (k==0) {
                    g.SetClip(shape);
                    g.DrawImageUnscaled(panel,Left-surface.Left,Top-surface.Top);
                    g.ResetClip();
                } else if (t<.68f) {
                    g.SetClip(shape);
                    DrawFaded(g,panel,new RectangleF(x-ax*size,y-ay*size,Width*size,Height*size),1-Ease(t,.06f,.68f));
                    g.ResetClip();
                }
                g.DrawPath(pen,shape);
            }
        }
        float grow=Ease(t,0,.9f), reveal=Ease(t,.35f,.91f);
        float ring=6*scale*(1-grow)+ball.Width*(22.25f/52)*grow;
        float dot=2*scale*(1-grow)+ball.Width*(21f/52)*grow;
        if (reveal<1) {
            using(var pen=new Pen(Color.FromArgb((int)(255*(1-reveal)),muted),scale*(1.3f+2.2f*grow)))
            using(var brush=new SolidBrush(Color.FromArgb((int)(255*(1-reveal)),muted))) {
                g.DrawEllipse(pen,x-ring,y-ring,2*ring,2*ring);
                g.FillEllipse(brush,x-dot,y-dot,2*dot,2*dot);
            }
        }
        float diameter=52*ring/22.25f;
        DrawFaded(g,ball.canvas,new RectangleF(x-diameter/2,y-diameter/2,diameter,diameter),reveal);
    }
    protected override void WndProc(ref Message msg)
    {
        if (msg.Msg==DpiChangedMessage) {
            if (Visible) ApplyScale(msg.WParam.ToInt32()&65535,SuggestedBounds(msg.LParam),false);
            return;
        }
        if (msg.Msg==0x007E && ball!=null && IsHandleCreated) { // WM_DISPLAYCHANGE
            BeginInvoke(new Action(delegate {
                if (IsDisposed) return;
                Form source=ball.Visible?(Form)ball:this;
                ApplyScale(WindowDpi(source),source.Bounds,ball.Visible);
            }));
        }
        const int WmSettingChange=0x001A,WmThemeChanged=0x031A;
        if ((msg.Msg==WmSettingChange || msg.Msg==WmThemeChanged) && ball!=null && theme==Theme.SystemDefault)
            ApplyTheme();
        if (msg.Msg==RestoreMessage) { RestorePanel(); return; }
        base.WndProc(ref msg);
    }
    int P(double x) { return (int)Math.Round(scale*x); }
    Font Face(string face,int size,bool bold)
    {
        return new Font(face,scale*size,bold?FontStyle.Bold:FontStyle.Regular,GraphicsUnit.Pixel);
    }

    async Task Poll()
    {
        timer.Stop();
        try {
            var data=await Task.Run(()=>meter.Read((long)(DateTime.UtcNow-Meter.Epoch).TotalSeconds));
            if (IsDisposed) return;
            if (switching || dragging!=0) { timer.Start(); return; }
            var next=meter.Reset==0 ? "等待 Codex 更新周额度" : data.Count==0 ? "本周暂无对话" : "";
            bool changed=note!=next || estimated!=meter.EstimatedUsed.HasValue || used!=meter.Used || reset!=meter.Reset || data.Count!=rows.Count
                || weekSeconds!=meter.WeekSeconds || forecastRate!=meter.ForecastRate || singleRate!=meter.SingleRate;
            if (!changed) {
                for (int i=0;i<data.Count;i++) {
                    var a=data[i]; var b=previous[i];
                    if (a.Name!=b.Name || a.Active!=b.Active || a.Tokens!=b.Tokens || a.TotalTokens!=b.TotalTokens || a.Time!=b.Time || a.Cost!=b.Cost
                        || a.Seconds!=b.Seconds || a.TotalSeconds!=b.TotalSeconds || a.Percent!=b.Percent || a.ThisWeek!=b.ThisWeek || a.PerHour!=b.PerHour)
                        { changed=true; break; }
                }
            }
            if (changed) {
                note=next; used=meter.Used; reset=meter.Reset; estimated=meter.EstimatedUsed.HasValue;
                weekSeconds=meter.WeekSeconds;
                forecastRate=meter.ForecastRate; singleRate=meter.SingleRate;
                previous=rows=data; SortRows();
            } else if (Visible && (paintedLive!=Estimate(true) || paintedFiveDay!=Estimate(false))) {
                Invalidate(new Rectangle(0,0,Width,P(ColumnTop)));
            }
        } catch (Exception) {
            if (IsDisposed) return;
            note="暂时无法读取 Codex，正在重试";
            Invalidate();
        }
        if (Visible && hover==0) HoverAt(0,true);
        if (tray.Visible || ball.Visible) UpdateTray();
        timer.Interval=rows.Any(r=>r.Active) ? 3000 : 6000;
        timer.Start();
    }
    void FitColumns(int width,int share,int recent,int lifetime)
    {
        widthDip=Math.Max(MinPanel,width);
        int space=widthDip-MinName-8;
        lifetimeWidth=Math.Min(lifetime,space-MinShare-MinRate);
        rateWidth=Math.Min(recent,space-MinShare-lifetimeWidth);
        shareWidth=Math.Min(share,space-rateWidth-lifetimeWidth);
    }
    void FitPanel(Rectangle area,bool force=false)
    {
        int width=Math.Min(preferredWidth,(int)(area.Width/scale));
        screenRows=Math.Max(1,((int)(area.Height/scale)-Start-10)/Step);
        if (!force && width==widthDip && visible==VisibleCount) return;
        FitColumns(width,shareWidth,rateWidth,lifetimeWidth);
        ResizeRows(VisibleCount);
        offset=Math.Min(offset,Math.Max(0,rows.Count-visible));
        scroll.Set(offset,true);
    }
    void ResizeRows(int count)
    {
        int h=Start+count*Step+10;
        visible=count;
        var size=new Size(P(widthDip),P(h));
        if (dragging!=0) {
            int x=(dragging&1)!=0 ? startBounds.Right-size.Width : startBounds.Left;
            int y=(dragging&4)!=0 ? startBounds.Bottom-size.Height : startBounds.Top;
            Bounds=new Rectangle(new Point(x,y),size);
        } else {
            ClientSize=size;
            if (!scaling) {
                var area=Screen.FromControl(this).WorkingArea;
                if (Bottom>area.Bottom) Top=Math.Max(area.Top,area.Bottom-Height-P(10));
            }
        }
        using (var outline=Round(0,0,widthDip,h,13)) Region=new Region(outline);
    }
    void UpdateRateInk()
    {
        totalInk=activeRate>0?UsageBall.RateInk(UsageBall.BarColor(activeRate,darkMode),darkMode):muted;
    }
    void SortRows()
    {
        int count=VisibleCount;
        if (count!=visible && WindowState!=FormWindowState.Minimized) ResizeRows(count);
        peakRate=peakLifetime=activeRate=0;
        foreach (var r in rows) {
            if (r.Active) activeRate+=r.PerHour;
            if (r.PerHour>0) r.RateBar=UsageBall.BarColor(r.PerHour,darkMode);
            peakRate=Math.Max(peakRate,r.PerHour);
            peakLifetime=Math.Max(peakLifetime,r.LifetimeRate);
        }
        activeRateText=activeRate.ToString("0.00");
        UpdateRateInk();
        rows=byTime ? rows.OrderByDescending(r=>r.Time).ThenByDescending(r=>r.Percent).ToList()
                    : rows.OrderByDescending(r=>r.Percent).ThenByDescending(r=>r.Cost).ThenByDescending(r=>r.Time).ToList();
        offset=Math.Max(0,Math.Min(offset,rows.Count-visible));
        if (scroll.Value>Math.Max(0,rows.Count-visible)) scroll.Set(offset,true);
        if (hover>=10 && !scroll.Moving) CheckPointer();
        if (Visible) Invalidate();
    }

    void ClearFeedback()
    {
        feedback.Stop(); pressed=hover=-1;
        glow.Set(0,true); rowLight.Set(0,true);
        sortHover.Set(0,true);
        tab.Set(byTime?1:0,true); scroll.Set(offset,true);
        tip.SetToolTip(this,null);
    }
    void StepFeedback()
    {
        bool wasScrolling=scroll.Moving;
        bool content=wasScrolling || rowTop.Moving || rowLight.Moving || tab.Moving;
        if (glow.Moving) Invalidate(new Rectangle(P(barLeft-1),P(HeaderCenter-17),P(130),P(35)));
        if (sortHover.Moving) InvalidateSort();
        glow.Step(); rowTop.Step(); rowLight.Step(); tab.Step(); sortHover.Step(); scroll.Step();
        if (content) Invalidate(new Rectangle(0,P(ColumnTop),Width,Height-P(ColumnTop)));
        if (wasScrolling && !scroll.Moving) CheckPointer();
        if (!glow.Moving && !rowTop.Moving && !rowLight.Moving && !tab.Moving && !sortHover.Moving && !scroll.Moving) feedback.Stop();
    }

    System.Drawing.Drawing2D.GraphicsPath Round(float x,float y,float w,float h,float radius)
    {
        var path=new System.Drawing.Drawing2D.GraphicsPath();
        float d=radius*2*scale;
        path.AddArc(x*scale,y*scale,d,d,180,90);
        path.AddArc((x+w)*scale-d,y*scale,d,d,270,90);
        path.AddArc((x+w)*scale-d,(y+h)*scale-d,d,d,0,90);
        path.AddArc(x*scale,(y+h)*scale-d,d,d,90,90);
        path.CloseFigure();
        return path;
    }
    void Fill(Graphics g,Color color,float x,float y,float w,float h,float r)
    {
        using (var path=Round(x,y,w,h,r))
        using (var brush=new SolidBrush(color)) g.FillPath(brush,path);
    }
    void RunningDot(Graphics g,int left,float centerY)
    {
        float radius=3*scale;
        using (var brush=new SolidBrush(green))
            g.FillEllipse(brush,left*scale,centerY-radius,2*radius,2*radius);
    }
    void Label(Graphics g,string text,Font font,Color color,int x,int y,int w,int h,TextFormatFlags align=TextFormatFlags.Left)
    {
        TextRenderer.DrawText(g,text,font,new Rectangle(P(x),P(y),P(w),P(h)),color,
            TextFormatFlags.NoPadding|TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|
            TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix|TextFormatFlags.PreserveGraphicsClipping|align);
    }
    void MetricBar(Graphics g,int x,int y,int width,double fraction,Color color)
    {
        Fill(g,barTrack,x,y+Step/2+10,width,3,1.5f);
        if (fraction<=0) return;
        float length=Math.Max(1f/scale,(float)(width*fraction));
        Fill(g,color,x,y+Step/2+10,length,3,Math.Min(1.5f,length/2));
    }
    void MetricCell(Graphics g,string text,int left,int y,int width,double fraction,Color color)
    {
        if (fraction>0) MetricBar(g,left+4,y,width-12,fraction,color);
        int space=width-8;
        bool compact=text.Length>=8 && TextRenderer.MeasureText(g,text,number,Size.Empty,
            TextFormatFlags.NoPadding|TextFormatFlags.SingleLine).Width>P(space);
        Label(g,text,compact?compactNumber:number,ink,left,y,space,Step,TextFormatFlags.Right);
    }
    static DateTime Local(double stamp) { return Meter.Epoch.AddSeconds(stamp).ToLocalTime(); }
    static string FormatTokens(long tokens)
    {
        string exact=tokens.ToString("N0",CultureInfo.InvariantCulture);
        if (tokens<10000) return exact;
        decimal wan=Math.Round(tokens/10000m,2,MidpointRounding.AwayFromZero);
        long yi=(long)(wan/10000);
        wan%=10000;
        return exact+"（"+(yi>0?yi+"亿":"")+(wan>0?wan.ToString("0.##",CultureInfo.InvariantCulture)+"万":"")+"）";
    }
    static string ShortName(string name)
    {
        if (name.Length<12 || name.IndexOf(" | ",StringComparison.Ordinal)!=4) return name;
        var parts=name.Split('|');
        if (parts.Length!=3) return name;
        string project=parts[1].Trim(),topic=parts[2].Trim();
        if (project.Length==0 || topic.Length==0 || parts[1]!=" "+project+" " || parts[2]!=" "+topic) return name;
        // 用闰年校验 MMDD，保留 0229。
        DateTime date;
        if (!DateTime.TryParseExact("2000"+name.Substring(0,4),"yyyyMMdd",CultureInfo.InvariantCulture,DateTimeStyles.None,out date)) return name;
        return project+" · "+topic;
    }
    string Share(Row r,bool thisWeek=false,string unit="%")
    {
        double percent=thisWeek ? r.ThisWeek : r.Percent;
        if (percent>=.01) return percent.ToString("0.00")+unit;
        if (percent>0) return "<0.01"+unit;
        if (reset==0 || r.Tokens==0) return "—";
        return "<1.00"+unit;
    }
    string Rate(Row r,bool lifetime=false,string unit="%/h")
    {
        if (lifetime ? r.TotalSeconds<=0 || r.Percent<=0 : reset==0 || used==0 || r.Tokens==0) return "—";
        double rate=lifetime?r.LifetimeRate:r.PerHour;
        return (rate>0 && rate<.01 ? "<0.01" : rate.ToString("0.00"))+unit;
    }
    int TextWidth(Graphics g,string text,Font font)
    {
        var flags=TextFormatFlags.NoPadding|TextFormatFlags.SingleLine;
        return (int)Math.Ceiling(TextRenderer.MeasureText(g,text,font,Size.Empty,flags).Width/scale);
    }
    void DrawUsedQuota(Graphics g,int x,bool tight)
    {
        var state=g.Save();
        g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        using (var dark=new SolidBrush(ink))
        using (var grey=new SolidBrush(muted))
            QuotaLabel.Draw(g,QuotaLabel.Text(used,estimated),tight?durationFont:value,tight?shortDuration:number,
                dark,grey,P(x),P(HeaderCenter-11+(tight?5:7)));
        g.Restore(state);
    }
    void DrawHeader(Graphics g)
    {
        paintedLive=Estimate(true);
        paintedFiveDay=Estimate(false);
        bool narrow=BothEstimates && widthDip<492;
        bool tight=BothEstimates && widthDip<471;
        int left=BothEstimates && widthDip<463?16:45;
        int percentX=left+(tight?30:narrow?32:61);
        int x=percentX+(tight?45:59);
        if (left==45) g.DrawImage(mark,new Rectangle(P(15),P(HeaderCenter-11),P(22),P(22)));
        Label(g,narrow?"已用":"本周已用",title,ink,left,HeaderCenter-21,percentX-left,21);
        if (HasQuota) DrawUsedQuota(g,percentX,tight);
        else Label(g,"—",tight?durationFont:value,ink,percentX,HeaderCenter-21,x-percentX,21);
        Label(g,narrow?"运行":"实际运行",title,muted,left,HeaderCenter+1,percentX-left,19);
        int minutes=(int)(weekSeconds/60);
        string elapsed=!HasQuota?"—":weekSeconds>0 && minutes==0?"<1m":
            String.Format(tight?"{0}h{1}m":"{0}h {1}m",minutes/60,minutes%60);
        Label(g,elapsed,tight || minutes>=6000?compactNumber:number,ink,percentX,HeaderCenter+1,x-percentX+5,19);

        int end=barLeft-4;
        if (BothEstimates) {
            string first=paintedLive,second=paintedFiveDay;
            bool compact=widthDip<506;
            Font digits=compact?shortDuration:durationFont;
            int gap=compact?3:4;
            int headingWidth=compact?57:61;
            int labelWidth=TextWidth(g,CurrentEstimate,small);
            int space=compact?46:54;
            int timeX=end-space;
            int labelX=timeX-labelWidth-gap;
            int forecastX=labelX-headingWidth;
            Label(g,Forecast,small,ink,forecastX,HeaderCenter-15,52,30);
            Fill(g,edge,(forecastX+48+labelX)/2,HeaderCenter-16,1,32,.5f);
            Label(g,CurrentEstimate,small,muted,labelX,HeaderCenter-20,timeX-labelX,19);
            Label(g,SingleEstimate,small,muted,labelX,HeaderCenter+1,timeX-labelX,19);
            Label(g,first,digits,first=="—"?muted:durationInk,timeX,HeaderCenter-20,space,19,TextFormatFlags.Right);
            Label(g,second,digits,second=="—"?muted:durationInk,timeX,HeaderCenter+1,space,19,TextFormatFlags.Right);
        } else if (realtime.Checked || fiveDay.Checked) {
            int forecastX=end-110;
            string time=paintedLive??paintedFiveDay;
            Label(g,Forecast,small,muted,forecastX,HeaderCenter-9,52,18);
            Label(g,time,durationFont,time=="—"?muted:durationInk,forecastX+52,HeaderCenter-9,58,18,TextFormatFlags.Right);
        }
    }
    void DrawNameHeader(Graphics g)
    {
        const string heading="对话名称";
        int left=compactNameHeader?10:16;
        Font font=compactNameHeader?small:body;
        int dot=left+TextWidth(g,heading,font)+(compactNameHeader?5:8);
        Label(g,heading,font,ink,left,ColumnCenter-15,dot-left,30);
        int live=rows.Count(r=>r.Active);
        if (live==0) return;
        RunningDot(g,dot,P(ColumnCenter-15)+P(30)/2f);
        Label(g,live.ToString(),small,muted,dot+10,ColumnCenter-15,sortLeft-dot-10,30);
    }
    void InvalidateSort()
    {
        Invalidate(new Rectangle(P(sortLeft-1),P(ColumnTop),P(sortWidth+2),P(Start-ColumnTop)));
    }
    void DrawSort(Graphics g)
    {
        int x=sortLeft;
        float hot=sortHover.Value,slide=tab.Value;
        bool down=pressed==3 && hover==3;
        if (hot>0 || down)
            Fill(g,Color.FromArgb(down?220:(int)(130*hot),darkMode?edge:Color.FromArgb(191,231,229)),x,ColumnCenter-12,sortWidth,24,6);
        var tone=Color.FromArgb((int)(muted.R+(accent.R-muted.R)*hot),
            (int)(muted.G+(accent.G-muted.G)*hot),(int)(muted.B+(accent.B-muted.B)*hot));
        int y=ColumnCenter-10+(down?1:0), shift=(int)Math.Round(20*slide);
        var state=g.Save();
        g.SetClip(new Rectangle(P(x),P(y),P(48),P(20)),System.Drawing.Drawing2D.CombineMode.Intersect);
        if (slide<1) Label(g,"按用量",small,tone,x+6,y-shift,41,20);
        if (slide>0) Label(g,"按时间",small,tone,x+6,y+20-shift,41,20);
        g.Restore(state);
        if (compactNameHeader) return;
        int arrow=x+53,tipY=y+14+(int)Math.Round(2*hot+4*Math.Min(slide,1-slide));
        using (var pen=new Pen(tone,Math.Max(1,scale*1.2f))) {
            g.DrawLine(pen,P(arrow),P(tipY-9),P(arrow),P(tipY));
            g.DrawLine(pen,P(arrow-3),P(tipY-3),P(arrow),P(tipY));
            g.DrawLine(pen,P(arrow+3),P(tipY-3),P(arrow),P(tipY));
        }
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g=e.Graphics;
        g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var frame=Round(.5f,.5f,widthDip-1,Start+visible*Step+9,12))
        using (var pen=new Pen(edge,Math.Max(1,scale))) g.DrawPath(pen,frame);
        g.InterpolationMode=System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        DrawHeader(g);
        int center=barLeft+(lastButton==6?16:lastButton==7?48:lastButton==1?80:112);
        if (glow.Value>0) {
            bool down=pressed==lastButton && hover==pressed;
            int inset=down?2:0;
            var tint=lastButton==2 ? (darkMode?Color.FromArgb(102,50,60):Color.MistyRose) : down ? edge : track;
            Fill(g,Color.FromArgb((int)(255*glow.Value),tint),center-14+inset,HeaderCenter-14+inset,28-2*inset,28-2*inset,5);
        }
        using (var pen=new Pen(muted,Math.Max(1,scale*1.3f))) {
            for (int i=-1;i<=1;i++) Fill(g,muted,barLeft+14.7f+i*5,HeaderCenter-1.3f,2.6f,2.6f,1.3f);
            if (!capturing) {
                g.DrawEllipse(pen,P(barLeft+42),P(HeaderCenter-6),P(12),P(12));
                Fill(g,muted,barLeft+46,HeaderCenter-2,4,4,2);
            }
            g.DrawLine(pen,P(barLeft+75),P(HeaderCenter),P(barLeft+86),P(HeaderCenter));
            g.DrawLine(pen,P(barLeft+107),P(HeaderCenter-5),P(barLeft+117),P(HeaderCenter+5));
            g.DrawLine(pen,P(barLeft+117),P(HeaderCenter-5),P(barLeft+107),P(HeaderCenter+5));
        }
        Fill(g,barTrack,16,UsageBar,widthDip-32,2,1);
        if (used>0) Fill(g,weekBar,16,UsageBar,Math.Max(2,(float)used*(widthDip-32)/100),2,1);
        if (e.ClipRectangle.Bottom<=P(ColumnTop)) return;
        using (var p=new Pen(edge,scale)) {
            int bottom=Start+visible*Step+10;
            for(int j=10;j<=14;j+=4) g.DrawLine(p,P(widthDip-j),P(bottom-6),P(widthDip-6),P(bottom-j));
        }
        DrawNameHeader(g);
        DrawSort(g);
        float slide=tab.Value;
        Divider(g,shareLeft,16);
        Divider(g,rateLeft,32);
        Divider(g,lifetimeLeft,128);
        Label(g,"周占比 (%)",small,muted,shareLeft+2,ColumnCenter-15,shareWidth-8,30,TextFormatFlags.Right);
        Label(g,LiveRate+"(%/h)",small,muted,rateLeft+2,ColumnCenter-17,rateWidth-8,17,TextFormatFlags.Right);
        string total=HasQuota ? activeRateText : "—";
        Label(g,"合计 "+total,compactNumber,totalInk,rateLeft+2,ColumnCenter+1,rateWidth-8,16,TextFormatFlags.Right);
        Label(g,"累计均速(%/h)",small,muted,lifetimeLeft+2,ColumnCenter-15,lifetimeWidth-8,30,TextFormatFlags.Right);
        using (var line=new Pen(rule)) g.DrawLine(line,P(16),P(Start-3),P(widthDip-16),P(Start-3));
        if (note!="") {
            Label(g,note,body,muted,10,Start,widthDip-20,34,TextFormatFlags.HorizontalCenter);
            return;
        }
        g.SetClip(new Rectangle(0,P(Start),Width,P(Step*visible)),System.Drawing.Drawing2D.CombineMode.Intersect);
        if (rowLight.Value>0) Fill(g,Color.FromArgb((int)(255*rowLight.Value),faint),
            9,Start+Step*rowTop.Value+1,widthDip-18,Step-2,6);
        for (int i=(int)scroll.Value;i<visible+scroll.Value && i<rows.Count;i++) {
            var r=rows[i]; int y=Start+(int)Math.Round(Step*(i-scroll.Value));
            if (r.Active) RunningDot(g,16,P(y)+P(Step)/2f);
            int x=29;
            if (slide>.83f) {
                DateTime local=Local(r.Time);
                int fade=(int)(Math.Min(1,(1-slide)*6)*128);
                var tone=Color.FromArgb(muted.R+(BackColor.R-muted.R)*fade/128,
                    muted.G+(BackColor.G-muted.G)*fade/128,muted.B+(BackColor.B-muted.B)*fade/128);
                Label(g,local.ToString(local.Date==DateTime.Today ? "HH:mm" : "MM/dd"),small,tone,x,y,43,Step);
            }
            x+=(int)Math.Round(45*slide);
            Label(g,ShortName(r.Name),body,ink,x,y,shareLeft-x-8,Step);
            MetricBar(g,29,y,shareLeft-37,Math.Min(1,r.ThisWeek/100),weekBar);
            MetricCell(g,Share(r,unit:""),shareLeft,y,shareWidth,Math.Min(1,r.Percent/100),shareBar);
            double relativeRate=peakRate>0 ? r.PerHour/peakRate : 0;
            MetricCell(g,Rate(r,unit:""),rateLeft,y,rateWidth,relativeRate,r.RateBar);
            double relativeLifetime=peakLifetime>0 ? r.LifetimeRate/peakLifetime : 0;
            MetricCell(g,Rate(r,true,""),lifetimeLeft,y,lifetimeWidth,relativeLifetime,lifetimeBar);
        }
        if (rows.Count>visible) {
            bool hot=grip==64 || dragging==64;
            Fill(g,hot?muted:(darkMode?Color.FromArgb(88,118,120):Color.FromArgb(170,195,196)),widthDip-(hot?12:11),ThumbTop,hot?5:3,ThumbHeight,1.5f);
        }
    }
    void Divider(Graphics g,int x,int code)
    {
        bool hot=dragging==code || grip==code;
        using (var p=new Pen(hot?accent:edge,hot?2*scale:scale))
            g.DrawLine(p,P(x),P(ColumnCenter-(hot?14:9)),P(x),P(ColumnCenter+(hot?14:9)));
    }

    int Hit(Point pt)
    {
        float x=pt.X/scale, y=pt.Y/scale;
        if (y<ColumnTop) {
            x-=barLeft;
            if (Math.Abs(y-HeaderCenter)>16 || x<0 || x>128) return 0;
            return x<32 ? 6 : x<64 ? 7 : x<96 ? 1 : 2;
        }
        if (y<Start-3) {
            if (x>=sortLeft && x<sortLeft+sortWidth) return 3;
            if (x>=10 && x<sortLeft) return 4;
            if (x>=shareLeft) return x<rateLeft?5:x<lifetimeLeft?8:9;
        }
        if (y>=Start && y<Start+visible*Step && note=="") {
            int i=(int)((y-Start)/Step);
            if (i+offset<rows.Count) return i+10;
        }
        return -1;
    }

    // 1、2、4、8 对应四条边，16、32、128 对应列分隔线，64 对应滚动条。
    int GripAt(Point p)
    {
        if (!ClientRectangle.Contains(p)) return 0;
        int dx=Math.Min(p.X,Width-p.X), dy=Math.Min(p.Y,Height-p.Y);
        if (rows.Count>visible && note=="" && p.X>=Width-P(14) && p.X<Width-P(5)
            && p.Y>=P(Start) && p.Y<P(Start+Step*visible)) return 64;
        int band=dx<=P(13) && dy<=P(13) ? P(13) : P(5);
        int edges=(dx<=band ? p.X<Width/2 ? 1:2 : 0) | (dy<=band ? p.Y<Height/2 ? 4:8 : 0);
        if (edges!=0) return edges;
        if (p.Y>=P(ColumnTop) && p.Y<P(Start-3)) {
            if (Math.Abs(p.X-P(shareLeft))<=P(6)) return 16;
            if (Math.Abs(p.X-P(rateLeft))<=P(6)) return 32;
            if (Math.Abs(p.X-P(lifetimeLeft))<=P(6)) return 128;
        }
        return 0;
    }
    void DragTo(Point p)
    {
        if (dragging==64) {
            float y=(p.Y-startBounds.Top)/scale-Start-thumbGrab;
            double fraction=Math.Max(0,Math.Min(1,y/(Step*visible-ThumbHeight)));
            int next=(int)Math.Round(fraction*(rows.Count-visible));
            if (next!=offset) { offset=next; scroll.Set(offset,true); Invalidate(); }
            return;
        }
        int dx=(int)Math.Round((p.X-dragOrigin.X)/scale);
        if (dragging>=16) {
            int limit=widthDip-MinName-8;
            if (dragging==16) shareWidth=Math.Max(MinShare,Math.Min(startShare-dx,limit-rateWidth-lifetimeWidth));
            else if (dragging==32) rateWidth=Math.Max(MinRate,Math.Min(startRate-dx,limit-shareWidth-lifetimeWidth));
            else lifetimeWidth=Math.Max(MinRate,Math.Min(startLifetime-dx,limit-shareWidth-rateWidth));
            Invalidate(new Rectangle(0,P(ColumnTop),Width,Height-P(ColumnTop)));
            return;
        }
        int width=widthDip, count=visible;
        if ((dragging&3)!=0) {
            bool left=(dragging&1)!=0;
            int room=left?startBounds.Right-workArea.Left:workArea.Right-startBounds.Left;
            width=Math.Max(MinPanel,Math.Min((int)(room/scale),startWidth+(left?-dx:dx)));
        }
        if ((dragging&12)!=0) {
            bool top=(dragging&4)!=0;
            int room=top?startBounds.Bottom-workArea.Top:workArea.Bottom-startBounds.Top;
            int fit=((int)(room/scale)-Start-10)/Step;
            int delta=(int)Math.Round((p.Y-dragOrigin.Y)/(Step*scale));
            count=Math.Max(1,Math.Min(Math.Min(fit,rows.Count),startRows+(top?-delta:delta)));
        }
        if (width==widthDip && count==visible) return;
        if (width!=widthDip) preferredWidth=width;
        FitColumns(width,startShare,startRate,startLifetime);
        if (count!=visible) maxRows=count;
        offset=Math.Min(offset,Math.Max(0,rows.Count-count));
        scroll.Set(offset,true);
        ResizeRows(count);
        Invalidate();
    }

    static bool IsButton(int hit) { return hit==1 || hit==2 || hit==3 || hit==6 || hit==7; }
    void CheckPointer()
    {
        var p=PointToClient(Cursor.Position);
        if (Visible) Track(p,true);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (dragging!=0) { DragTo(PointToScreen(e.Location)); return; }
        if (!switching) Track(e.Location,false);
    }
    void Track(Point p,bool refresh)
    {
        int next=pressed<0 ? GripAt(p) : 0;
        if (grip!=next) {
            if (grip==64 || next==64) Invalidate(new Rectangle(Width-P(15),P(Start),P(15),Height-P(Start)));
            else if (grip>=16 || next>=16) Invalidate(new Rectangle(0,P(ColumnTop),Width,P(Start-ColumnTop)));
            grip=next; refresh=true;
        }
        HoverAt(grip==0 && ClientRectangle.Contains(p)?Hit(p):-1,refresh);
        if (grip!=0) Cursor=grip==64 ? LayerWindow.LinkCursor : grip==5 || grip==10 ? Cursors.SizeNWSE :
            grip==6 || grip==9 ? Cursors.SizeNESW : grip==4 || grip==8 ? Cursors.SizeNS : Cursors.SizeWE;
    }
    void HoverAt(int hit,bool refresh)
    {
        if (scroll.Moving && hit>=10) return;
        if (hit!=hover) {
            sortHover.Set(hit==3?1:0);
            bool button=IsButton(hit) && hit!=3;
            if (button && hit!=lastButton) { lastButton=hit; glow.Set(0,true); }
            glow.Set(button ? 1:0);
            if (hit>=10) rowTop.Set(hit-10,rowLight.Value==0 || Math.Abs(rowTop.Value-hit+10)>2);
            rowLight.Set(hit>=10?1:0);
            hover=hit;
            if (glow.Moving || sortHover.Moving || rowTop.Moving || rowLight.Moving) feedback.Start();
        } else if (!refresh) return;
        Cursor=IsButton(hit) ? LayerWindow.LinkCursor : Cursors.Default;
        string text="";
        if (hit==0 && HasQuota) text=HeaderHint();
        if (hit==3) text=byTime?"最近活跃的对话在前。点击改按累计周占比排序。":"累计周占比从高到低。点击改按最近活动时间排序。";
        if (hit==4) text="名称下的进度条表示本轮周额度占比，满格为一周额度。";
        if (hit==1) text=!tray.Visible ? "最小化到任务栏" : ballWhenHidden.Checked ? "最小化并显示悬浮球" : "最小化到托盘";
        if (hit==2) text=tray.Visible?"收进托盘":"退出程序";
        if (hit==6) text="菜单";
        if (hit==7) text="切换为悬浮球";
        if (hit==5) text="周占比跨周累加，满格代表一周额度。";
        if (hit==8) text=LiveRate+"按近 10 分钟的消耗加权，越近权重越高。\n满格代表本列最高值，颜色从青绿渐变至红色，20%/h 时为红色。\n合计只含运行中的对话，与悬浮球波浪同色。";
        if (hit==9) text="累计用量 ÷ 实际运行时长。满格代表本列最高值。\n主对话与子代理重叠的时间只算一次。";
        if (hit>=10) {
            var r=rows[offset+hit-10];
            var span=TimeSpan.FromSeconds(r.Seconds);
            var total=TimeSpan.FromSeconds(r.TotalSeconds);
            text=r.Name+"\n"+Local(r.Time).ToString("MM-dd HH:mm")+(r.Active?"  ·  运行中":"")+"\n"+
                 "总 Token "+FormatTokens(r.TotalTokens)+"\n"+
                 "本周占比 "+Share(r,true)+"  ·  累计周占比 "+Share(r)+"\n"+
                 String.Format("本周运行 {0}:{1:00}:{2:00}  ·  "+LiveRate+" {3}\n",
                    (int)span.TotalHours,span.Minutes,span.Seconds,Rate(r))+
                 String.Format("累计运行 {0}:{1:00}:{2:00}  ·  累计均速 {3}",
                    (int)total.TotalHours,total.Minutes,total.Seconds,Rate(r,true));
        }
        if (grip==16 || grip==32 || grip==128) text="拖动调整列宽";
        forecastTip=hit==0 && HasQuota && (realtime.Checked || fiveDay.Checked);
        tip.OwnerDraw=forecastTip || darkMode;
        if (tip.GetToolTip(this)!=text) tip.SetToolTip(this,text);
    }
    protected override void OnMouseLeave(EventArgs e) { if (dragging==0) Track(new Point(-1,-1),false); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button!=MouseButtons.Left || switching) return;
        int handle=GripAt(e.Location);
        if (handle!=0) {
            ClearFeedback();
            dragging=grip=handle; startBounds=Bounds; workArea=Screen.FromControl(this).WorkingArea;
            startWidth=widthDip; startRows=visible; startShare=shareWidth; startRate=rateWidth; startLifetime=lifetimeWidth;
            dragOrigin=PointToScreen(e.Location); Capture=true;
            if (handle==64) {
                thumbGrab=e.Y/scale-ThumbTop;
                if (thumbGrab<0 || thumbGrab>ThumbHeight) { thumbGrab=ThumbHeight/2; DragTo(dragOrigin); }
            }
            return;
        }
        int hit=Hit(e.Location);
        if (hit==0) { ReleaseCapture(); SendMessage(Handle,0xA1,(IntPtr)2,IntPtr.Zero); return; }
        if (!IsButton(hit)) return;
        Capture=true; pressed=hit; HoverAt(hit,false);
        if (hit==3) { InvalidateSort(); return; }
        if (hit==lastButton) glow.Set(1,true);
        Invalidate(new Rectangle(P(barLeft-1),P(HeaderCenter-17),P(130),P(35)));
    }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture && dragging!=0) {
            dragging=0; CheckPointer(); Invalidate();
        }
        if (!Capture && pressed!=-1) {
            if (pressed==3) InvalidateSort();
            pressed=-1;
            Invalidate(new Rectangle(P(barLeft-1),P(HeaderCenter-17),P(130),P(35)));
        }
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button!=MouseButtons.Left) return;
        if (dragging!=0) { Capture=false; return; }
        if (pressed<0) return;
        int hit=pressed;
        Capture=false;
        if (switching || !ClientRectangle.Contains(e.Location) || Hit(e.Location)!=hit) return;
        if (hit==6) menu.Show(this,new Point(P(barLeft-1),P(HeaderCenter+15)));
        if (hit==7) ToBall();
        if (hit==1) MinimizePanel();
        if (hit==2) Close();
        if (hit==3) {
            byTime=!byTime; offset=0;
            tab.Set(byTime?1:0); scroll.Set(0,true);
            SortRows(); HoverAt(3,true); feedback.Start();
        }
    }
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (switching || dragging!=0 || rows.Count<=visible) return;
        int next=Math.Max(0,Math.Min(rows.Count-visible,offset-Math.Sign(e.Delta)*2));
        if (next==offset) return;
        offset=next; scroll.Set(offset); rowLight.Set(0,true);
        if (hover>=10) { hover=-1; tip.SetToolTip(this,null); }
        feedback.Start();
    }
}
