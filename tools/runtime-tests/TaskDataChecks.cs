using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;
using Elts.Operator;
using Newtonsoft.Json.Linq;

internal static class TaskDataChecks
{
    private static void Check(bool value,string message){if(!value)throw new Exception(message);}
    private static JObject Event(string type,double time,JObject fields=null)
    {var p=fields??new JObject();if(p["blockId"]==null)p["blockId"]="attempt-1";return new JObject{["eventType"]=type,["monotonicTicks"]=(long)(time*TimeSpan.TicksPerSecond),["payload"]=p};}
    public static JObject Fixture()
    {
        var events=new List<JObject>{Event("BlockMetadata",10,new JObject{["condition"]="WE_FT"}),Event("BlockStarted",10)};
        for(int i=0;i<3;i++)events.Add(Event("AimObserved",10+i*0.1,new JObject{["valid"]=true,["observationTicks"]=(long)((10+i*0.1)*TimeSpan.TicksPerSecond),["maximumGapSeconds"]=0.25,["directionX"]=Math.Sin(i*Math.PI/180),["directionY"]=0,["directionZ"]=Math.Cos(i*Math.PI/180),["angularErrorDeg"]=i*2}));
        events.Add(Event("ShotFired",10.3,new JObject{["outcome"]="Hit",["angularErrorDeg"]=1,["centerOffsetMm"]=4}));
        events.Add(Event("TargetHit",10.3));
        events.Add(Event("BlockPaused",11,new JObject{["activeSeconds"]=1}));
        events.Add(Event("AimObserved",13,new JObject{["valid"]=true,["angularErrorDeg"]=100}));
        events.Add(Event("BlockResumed",21));
        events.Add(Event("ShotFired",21.25,new JObject{["outcome"]="Miss",["angularErrorDeg"]=5,["centerOffsetMm"]=20}));
        events.Add(Event("BlockEnded",22.5,new JObject{["activeSeconds"]=2.5,["reason"]="operator_stop"}));
        events.Add(Event("BlockSkipped",23,new JObject{["blockId"]="attempt-2",["condition"]="WE_FT",["reason"]="Skipped fixture"}));
        return TaskDataReview.Build(events);
    }
    public static void Run(string root)
    {
        CheckAnalysisScreen(root);
        var result=Fixture();var a=result["attempts"][0];
        Check((double)a["shotsPerSecond"]==0.8 && (double)a["hitsPerSecond"]==0.4 && (double)a["missesPerSecond"]==0.4,"Rates exclude ten-second pause");
        Check((double)a["accuracyPercent"]==50,"Accuracy uses accepted shots");
        Check((double)a["aimErrorVarianceDeg2"]==4,"Sample variance of 0,2,4 is 4 deg squared");
        Check(Math.Abs((double)a["meanAimSpeedDegPerSecond"]-10)<1e-6,"Known angular motion is 10 degrees per second");
        Check(Math.Abs((double)a["aimObservedSeconds"]-0.2)<1e-8,"Motion coverage excludes pause");
        Check((int)a["aimObservations"]==3,"Paused aim excluded");
        Check((double)a["meanShotErrorDeg"]==3 && (double)a["p95ShotErrorDeg"]==5 && (double)a["meanMissOffsetMm"]==20,"Shot geometry aggregates and percentile");
        Check(a["seconds"].Count()==3 && (double)a["seconds"][2]["exposureSeconds"]==0.5 && (int)a["seconds"][2]["shots"]==0,"Partial final second and quiet bins retained");
        Check((double)a["shotDetails"][1]["activeSeconds"]==1.25,"Shot time excludes pause");
        Check(result["attempts"][1]["shots"].Type==JTokenType.Null,"Skipped attempt is unavailable, never zero performance");
        var sparse=TaskDataReview.Build(new[]{Event("BlockMetadata",0),Event("BlockStarted",0),Event("ShotFired",0.5,new JObject{["outcome"]="Hit"}),Event("ShotFired",1),Event("BlockEnded",2)})["attempts"][0];
        Check((int)sparse["hits"]==1 && sparse["misses"].Type==JTokenType.Null && (string)sparse["shotDetails"][1]["outcome"]=="Unknown","A shot without a recorded outcome stays unknown, never a miss");
        Check(sparse["meanShotErrorDeg"].Type==JTokenType.Null && sparse["aimCoveragePercent"].Type==JTokenType.Null,"Missing geometry remains unavailable");
        Check(sparse["headHits"].Type==JTokenType.Null,"Hits without a region remain unavailable rather than becoming body hits");
        var regional=TaskDataReview.Build(new[]{
            Event("BlockMetadata",0,new JObject{["condition"]="WE_MT"}),Event("BlockStarted",0),
            Event("WeaponConfigured",0,new JObject{["magazineCapacity"]=20}),
            Event("ShotFired",.1,new JObject{["outcome"]="Hit",["hitRegion"]="body",["damage"]=2,["remainingHealth"]=1,["targetId"]="target-1",["magazineBefore"]=20,["magazineAfter"]=19}),
            Event("TargetHit",.1),Event("ShotFired",.2,new JObject{["outcome"]="Hit",["hitRegion"]="limb",["damage"]=1,["remainingHealth"]=0,["targetId"]="target-1"}),
            Event("TargetHit",.2),Event("TargetDestroyed",.2),
            Event("ShotFired",.3,new JObject{["outcome"]="Cover",["coverId"]="crate-stack"}),
            Event("WeaponReloaded",.4),Event("WeaponDryFire",.5),Event("BlockEnded",1)
        })["attempts"][0];
        Check((int)regional["bodyHits"]==1 && (int)regional["limbHits"]==1 && (int)regional["headHits"]==0,"Region counts preserve each hit type");
        Check((int)regional["coverHits"]==1 && (int)regional["targetKills"]==1 && (double)regional["damageDealt"]==3,"Cover, kill and total damage are separate");
        Check((int)regional["misses"]==0 && (int)regional["reloads"]==1 && (int)regional["dryFires"]==1,"Cover is counted separately; reload and dry fire do not add scored shots");
        Check(Math.Abs((double)regional["accuracyPercent"]-200.0/3)<1e-8,"Cover still reduces shot accuracy");
        Check((int)regional["magazineCapacity"]==20 && (int)regional["shotDetails"][0]["magazineAfter"]==19,"Review preserves magazine capacity and shot ammunition state");
        var live=TaskDataReview.Build(new[]{Event("BlockMetadata",0),Event("BlockStarted",0),Event("ShotFired",0.5)})["attempts"][0];
        Check(live["misses"].Type==JTokenType.Null,"Shot without an outcome cannot be claimed as miss");
        var gapEvents=new List<JObject>{Event("BlockMetadata",0),Event("BlockStarted",0)};
        foreach(var point in new[]{(0.0,0.0,true),(.1,1.0,true),(.2,0.0,false),(.3,90.0,true),(1.0,180.0,true),(1.1,181.0,true)})
            gapEvents.Add(Event("AimObserved",point.Item1,new JObject{["valid"]=point.Item3,["observationTicks"]=point.Item1*TimeSpan.TicksPerSecond,["maximumGapSeconds"]=.25,["directionX"]=Math.Sin(point.Item2*Math.PI/180),["directionY"]=0,["directionZ"]=Math.Cos(point.Item2*Math.PI/180)}));
        gapEvents.Add(Event("BlockEnded",2));
        var gaps=TaskDataReview.Build(gapEvents)["attempts"][0];
        Check(Math.Abs((double)gaps["aimPathDeg"]-2)<1e-6 && Math.Abs((double)gaps["aimObservedSeconds"]-.2)<1e-8,"Invalid observations and excessive gaps never contribute large false jumps");
        Check((int)gaps["aimObservations"]==6 && (int)gaps["validAimObservations"]==5,"Invalid observations remain visible in coverage");
        string folder=Path.Combine(root,"partial-review");Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder,"events.ndjson"),Event("BlockMetadata",0).ToString(Newtonsoft.Json.Formatting.None)+"\n"+Event("BlockSkipped",1).ToString(Newtonsoft.Json.Formatting.None));
        Check((string)TaskDataReview.Read(folder)["attempts"][0]["status"]=="Started","Trailing valid JSON without newline is excluded");
        // Head IMU files appear in a review only when the recording has them. Invented events and bytes.
        Check(Fixture()["headImu"]==null && TaskDataReview.Read(folder)["headImu"]==null,"A recording without IMU data has no headImu entry");
        var imuEvent=new Func<string,JObject,JObject>((state,extra)=>{extra["state"]=state;return Event(TaskDataReview.HeadImuEventType,2,extra);});
        var refused=TaskDataReview.Build(new[]{imuEvent("stream-unavailable",new JObject{["detail"]="refused"})})["headImu"];
        Check((string)refused["unavailable"]=="refused" && ((JArray)refused["files"]).Count==0,"A refused IMU stream is reported");
        string imuFolder=Path.Combine(root,"imu-review");Directory.CreateDirectory(imuFolder);
        File.WriteAllText(Path.Combine(imuFolder,"events.ndjson"),String.Concat(new[]{imuEvent("stream-unavailable",new JObject{["detail"]="refused"}),imuEvent("stream-open",new JObject()),
            imuEvent("file-closed",new JObject{["file"]="head-imu-A.csv",["samples"]=3,["droppedSamples"]=0,["complete"]=true})}.Select(e=>e.ToString(Newtonsoft.Json.Formatting.None)+"\n")));
        File.WriteAllText(Path.Combine(imuFolder,"head-imu-A.csv"),"12345");File.WriteAllText(Path.Combine(imuFolder,"head-imu-B.csv"),"1234567");
        File.WriteAllText(Path.Combine(imuFolder,"head-imu-notes.txt"),"x");
        var imu=TaskDataReview.Read(imuFolder)["headImu"];var imuList=(JArray)imu["files"];
        Check((string)imu["unavailable"]=="" && imuList.Count==2,"A stream that later opened is not reported unavailable; only CSV files are listed");
        Check((string)imuList[0]["file"]=="head-imu-A.csv" && (int)imuList[0]["samples"]==3 && (bool)imuList[0]["complete"] && (long)imuList[0]["bytes"]==5,"A closed IMU file carries its count and size");
        Check((string)imuList[1]["file"]=="head-imu-B.csv" && imuList[1]["samples"].Type==JTokenType.Null && !(bool)imuList[1]["complete"] && (long)imuList[1]["bytes"]==7,"A file without a closing event is listed as incomplete");
        Check(TaskDataReview.IsHeadImuFile("head-imu-LHR-1.csv") && !TaskDataReview.IsHeadImuFile("head-imu-x.json") && !TaskDataReview.IsHeadImuFile("..\\head-imu-x.csv") && !TaskDataReview.IsHeadImuFile("imu.csv"),"Head IMU file names");
        var timed=(JArray)Fixture()["attempts"];
        Check((long)timed[0]["startTicks"]==100_000_000 && (long)timed[0]["endTicks"]==225_000_000,"An attempt carries its start and end on the session clock, pauses included");
        Check(timed[1]["startTicks"].Type==JTokenType.Null && timed[1]["endTicks"].Type==JTokenType.Null,"A skipped attempt has no interval");
        Check(TaskDataReview.Build(new[]{Event("BlockMetadata",0),Event("BlockStarted",1)})["attempts"][0]["endTicks"].Type==JTokenType.Null,"A running attempt has no end yet");
        CheckHeadMotion(root);
        CheckHeadImuExport(root);
        string exportRoot=Path.Combine(root,"metric-collection");var collection=new ParticipantCollection(exportRoot);
        collection.SaveParticipant("00123");
        collection.Import(folder,"00123","visit-A",result.ToString());
        string other=Path.Combine(root,"second-participant");Directory.CreateDirectory(other);File.WriteAllText(Path.Combine(other,"events.ndjson"),"");
        collection.Import(other,"=SUM(1,2)","",result.ToString());
        using(var db=new CollectionSqlite(collection.DatabasePath))
        {
            Check(db.Query("SELECT * FROM task_results").Count==4,"SQL has one row per attempt");
            Check(db.Query("SELECT * FROM task_seconds").Count==6 && db.Query("SELECT * FROM task_shots").Count==4,"SQL detail views match shared review");
            Check(db.Query("SELECT typeof(shotsPerSecond) AS kind FROM task_results WHERE blockId='attempt-1'")[0]["kind"]=="real","SQL metrics are numeric");
            Check(db.Query("SELECT DISTINCT visitId FROM task_results WHERE participantCode='00123'")[0]["visitId"]=="visit-A","Results carry the recording's visit ID");
            Check(db.Query("SELECT visitId,sessionId FROM task_results WHERE participantCode='=SUM(1,2)'").All(r=>r["visitId"]==r["sessionId"]),"A recording without a visit ID is its own visit");
        }
        string workbook=collection.ExportResults();
        using(var zip=ZipFile.OpenRead(workbook))
        {
            XNamespace ns="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            XDocument Sheet(int number){using(var input=zip.GetEntry("xl/worksheets/sheet"+number+".xml").Open())return XDocument.Load(input);}
            XDocument book;using(var input=zip.GetEntry("xl/workbook.xml").Open())book=XDocument.Load(input);
            Check(String.Join(",",book.Descendants(ns+"sheet").Select(s=>(string)s.Attribute("name")))=="Results,Shots,Timeline,Metric guide,Recordings,Handoff","Results workbook includes the source manifest");
            var results=Sheet(1);
            Check(results.Descendants(ns+"row").Count()==5,"Results has every participant's attempts in one sheet");
            Check(Sheet(2).Descendants(ns+"row").Count()==5 && Sheet(3).Descendants(ns+"row").Count()==7,"Shots and timeline cover every participant");
            Check(results.Descendants(ns+"f").Count()==0 && results.Descendants(ns+"t").Any(t=>t.Value=="=SUM(1,2)"),"Participant text never becomes an Excel formula");
            Check(results.Descendants(ns+"t").Any(t=>t.Value=="00123"),"Excel preserves leading-zero participant code");
            string handoffSheet=Sheet(6).ToString();
            Check(handoffSheet.Contains("100000000") && handoffSheet.Contains("225000000") && handoffSheet.IndexOf("Imu",StringComparison.OrdinalIgnoreCase)>=0,"Handoff carries each test's interval and its head IMU file column");
            Check(results.Descendants(ns+"t").Any(t=>t.Value=="Visit Id") && results.Descendants(ns+"t").Any(t=>t.Value=="visit-A"),"Results sheet has a visit column");
            Check(!zip.Entries.Any(e=>{using(var reader=new StreamReader(e.Open()))return reader.ReadToEnd().Contains("Private Name");}),"Results export identifies participants by code, never name");
            Check(results.Descendants(ns+"autoFilter").Count()==1 && results.Descendants(ns+"pane").Count()==1,"Workbook filters and frozen headers");
            foreach(var entry in zip.Entries.Where(e=>e.FullName.EndsWith(".xml") || e.FullName.EndsWith(".rels")))using(var input=entry.Open())XDocument.Load(input);
        }
        string owner;
        using(var db=new CollectionSqlite(collection.DatabasePath))
            owner=db.Query("SELECT id FROM participants WHERE code=?","00123")[0]["id"];
        Check(collection.PreviewExport("visit",owner,"visit-A","","").StartsWith("2 result rows"),"Visit export preview has only the matching attempts");
        using(var scoped=ZipFile.OpenRead(collection.ExportResults("visit",owner,"visit-A")))
        using(var input=scoped.GetEntry("xl/worksheets/sheet5.xml").Open())
        {
            string manifest=new StreamReader(input).ReadToEnd();
            Check(manifest.Contains("visit-A") && !manifest.Contains("=SUM"),"Scoped manifest identifies only the selected visit");
        }
        // Keep a fictional example for independent spreadsheet-reader inspection.
        string examples=Path.Combine(Environment.CurrentDirectory,"test-results");Directory.CreateDirectory(examples);
        File.Copy(workbook,Path.Combine(examples,"task-metrics-fixture.xlsx"),true);
        Console.WriteLine("PASS: task metrics, SQL views and Excel workbook checks");
    }
    // Head movement graph data. Every row here is invented: this checks the reduction of
    // file rows to graph columns, not any tracker, IMU, unit or timing.
    private static void CheckHeadMotion(string root)
    {
        string folder=Path.Combine(root,"head-motion");Directory.CreateDirectory(folder);
        string samples=Path.Combine(folder,"samples.ndjson");
        const long start=10_000_000;
        Func<long,string,string> sample=(ticks,head)=>"{\"schemaVersion\":\"elts.samples.v2\",\"sequence\":1,\"monotonicTicks\":"+ticks+",\"head\":"+head+",\"weapon\":{\"pose\":[9,9,9,0,0,0,1]}}\n";
        // Two samples in the first 20 ms bin, an untracked head, then one sample a second later.
        File.WriteAllText(samples,sample(start,"{\"trackerId\":\"H\",\"pose\":[1,2,3,0,0,0,1]}")+sample(start+50_000,"{\"pose\":[3,2,-1,0,0,0,1]}")+
            sample(start+100_000,"{\"connection\":\"Connected\",\"validity\":\"Unavailable\"}")+sample(start+10_000_000,"{\"pose\":[5,6,7,0,0,0,1]}"));
        var series=new HeadMotionSeries();
        var position=JObject.Parse(series.Json(folder,"position",0));
        Check((bool)position["ok"] && (int)position["samples"]==3 && (string)position["file"]=="samples.ndjson","Untracked head samples are not drawn; the weapon pose is never read as the head");
        Check(((JArray)position["t"]).Count==2 && Math.Abs((double)position["t"][0]-0.01)<1e-9 && Math.Abs((double)position["t"][1]-1.01)<1e-9,"Time is seconds from the first tracking sample, at bin centres");
        Check((double)position["x"]["min"][0]==1 && (double)position["x"]["max"][0]==3 && (double)position["x"]["mean"][0]==2 && (double)position["z"]["min"][0]==-1 && (double)position["z"]["max"][0]==3,"A column keeps the minimum, maximum and mean of each axis");
        Check((double)position["y"]["mean"][1]==6 && Math.Abs((double)position["columnSeconds"]-0.02)<1e-12,"Axes stay separate; a short recording uses one bin per column");
        // A growing file: a trailing partial line waits; the completed line is read without re-reading the rest.
        File.AppendAllText(samples,sample(start+20_000_000,"{\"pose\":[8,8,8,0,0,0,1]}").TrimEnd('\n'));
        Check((int)JObject.Parse(series.Json(folder,"position",0))["samples"]==3,"A partial trailing line is not drawn");
        File.AppendAllText(samples,"\n");
        var grown=JObject.Parse(series.Json(folder,"position",0));
        Check((int)grown["samples"]==4 && (double)grown["x"]["mean"][2]==8 && (double)grown["x"]["mean"][0]==2,"New complete lines are added to what was already read");
        var recent=JObject.Parse(series.Json(folder,"position",0.5));
        Check(((JArray)recent["t"]).Count==1 && (double)recent["x"]["mean"][0]==8,"A time span keeps only the latest data");
        // A long recording is reduced to at most the column limit, and extremes survive the reduction.
        var many=new System.Text.StringBuilder();
        for(int i=0;i<5000;i++)many.Append(sample(start+30_000_000+i*200_000L,"{\"pose\":["+(i==2500?99:0)+",0,0,0,0,0,1]}"));
        File.AppendAllText(samples,many.ToString());
        var reduced=JObject.Parse(series.Json(folder,"position",0));
        Check(((JArray)reduced["t"]).Count<=HeadMotionSeries.MaximumColumns && reduced["x"]["max"].Any(value=>(double)value==99),"A long recording is reduced to the column limit without losing a spike");
        // The IMU file shares the time axis; accelerometer and gyroscope come from their own columns.
        Check(!(bool)JObject.Parse(series.Json(folder,"accel",0))["ok"],"A recording without an IMU file says so");
        File.WriteAllText(Path.Combine(folder,"head-imu-LHR-TEST.csv"),"monotonicTicks,steamVrSampleTimeSeconds,accelX,accelY,accelZ,gyroX,gyroY,gyroZ,offScaleFlags\n"+
            (start+10_000_000)+",5.0,1,2,3,4,5,6,0\n"+(start+10_000_000)+",5.001,3,2,3,4,5,8,0\n"+(start+10_000_000)+",5.002,NaN,2,3,4,5,6,0\n");
        var accel=JObject.Parse(series.Json(folder,"accel",0));var gyro=JObject.Parse(series.Json(folder,"gyro",0));
        Check((int)accel["samples"]==2 && (int)accel["skippedRows"]==1 && (string)accel["file"]=="head-imu-LHR-TEST.csv","The header is skipped and a non-finite row is counted, not drawn");
        Check((double)accel["x"]["mean"][0]==2 && (double)accel["z"]["mean"][0]==3 && (double)gyro["x"]["mean"][0]==4 && (double)gyro["z"]["max"][0]==8,"Accelerometer and gyroscope read their own columns");
        Check(Math.Abs((double)accel["t"][0]-1.01)<1e-9,"IMU time uses the same zero as head position");
        Check(Throws(()=>series.Json(folder,"other",0)) && Throws(()=>series.Json(folder,"position",-1)),"Unknown sources and time spans are refused");
        // One test's interval: only its data, time measured from its start, and an axis that spans the whole test.
        var test=JObject.Parse(series.Json(folder,"position",0,start+10_000_000,start+25_000_000));
        Check(((JArray)test["t"]).Count==2 && (double)test["x"]["mean"][0]==5 && (double)test["x"]["mean"][1]==8,"An interval keeps only the data inside it");
        Check(Math.Abs((double)test["t"][0]-0.01)<1e-9 && (long)test["originTicks"]==start+10_000_000 && (double)test["startSeconds"]==0 && Math.Abs((double)test["endSeconds"]-1.5)<1e-9,"Interval time starts at the test's start and the axis spans the whole test");
        Check(((JArray)JObject.Parse(series.Json(folder,"position",0,start+3_000_000,start+4_000_000))["t"]).Count==0,"An interval with no data is empty, not an error");
        Check(Throws(()=>series.Json(folder,"position",0,10,5)),"A reversed interval is refused");
    }
    private static bool Throws(Action action){try{action();return false;}catch(ArgumentException){return true;}}

    // Per-test IMU exports. Invented rows: this checks which rows go to which test and how they
    // are labelled, not any tracker or IMU.
    private static void CheckHeadImuExport(string root)
    {
        string folder=Path.Combine(root,"7-imu-export"),exports=Path.Combine(root,"imu-exports");Directory.CreateDirectory(folder);Directory.CreateDirectory(exports);
        Func<string,double,string,string,string> marker=(type,time,block,condition)=>Event(type,time,new JObject{["blockId"]=block,["condition"]=condition}).ToString(Newtonsoft.Json.Formatting.None)+"\n";
        File.WriteAllText(Path.Combine(folder,"events.ndjson"),
            marker("BlockMetadata",1,"WE_FT-attempt-01","WE_FT")+marker("BlockStarted",1,"WE_FT-attempt-01","WE_FT")+marker("BlockEnded",2,"WE_FT-attempt-01","WE_FT")+
            marker("BlockSkipped",2.5,"NE_FT-attempt-01","NE_FT")+
            marker("BlockMetadata",3,"WE_MT-attempt-01","WE_MT")+marker("BlockStarted",3,"WE_MT-attempt-01","WE_MT"));
        File.WriteAllText(Path.Combine(folder,"participant.json"),"{\"participantId\":\"0042\",\"visitId\":\"visit-9\"}");
        Check(Throws<IOException>(()=>HeadImuExport.Export(folder,exports,null)),"A recording without an IMU file cannot be exported");
        const string header="monotonicTicks,steamVrSampleTimeSeconds,accelX,accelY,accelZ,gyroX,gyroY,gyroZ,offScaleFlags";
        Func<long,string> row=ticks=>ticks+",5.5,1,2,3,4,5,6,0\n";
        // Practice rows before the first test, rows in each test, a row between tests, and a cut-off final row.
        File.WriteAllText(Path.Combine(folder,"head-imu-LHR-TEST.csv"),header+"\n"+row(5_000_000)+row(10_000_000)+row(15_000_000)+row(20_000_000)+row(25_000_000)+row(30_000_000)+row(31_000_000)+"32000000,5.5,1,2");
        var tests=HeadImuExport.Tests(folder);
        Check(tests.Count==2 && tests[0].BlockId=="WE_FT-attempt-01" && tests[0].Participant=="0042" && tests[0].Visit=="visit-9" && tests[0].Recording=="7-imu-export" && tests[0].StartTicks==10_000_000 && tests[0].EndTicks==20_000_000,"Tests carry their identity and interval; a skipped test is left out");
        Check(tests[1].Condition=="WE_MT" && tests[1].EndTicks==null,"A test the recording stopped in has no end");
        string one=HeadImuExport.Export(folder,exports,"WE_FT-attempt-01");
        var lines=File.ReadAllLines(one);
        Check(Path.GetFileName(one).StartsWith("head-imu_participant-0042_WE_FT-attempt-01_7-imu-export-") && one.EndsWith(".csv"),"A test export is named for its participant, test and recording");
        Check(lines.Length==4 && lines[0]==HeadImuExport.IdentifyingColumns+","+header,"A test export has the identifying columns, then the original ones");
        Check(lines[1]=="0042,visit-9,7-imu-export,WE_FT,WE_FT-attempt-01,0,10000000,5.5,1,2,3,4,5,6,0" && lines[2].StartsWith("0042,visit-9,7-imu-export,WE_FT,WE_FT-attempt-01,0.5,15000000,") && lines[3].Contains(",1,20000000,"),"Rows from the start to the end marker are kept unchanged behind their labels");
        Check(Throws<IOException>(()=>HeadImuExport.Export(folder,exports,"NE_FT-attempt-01")),"A test that never started has no rows to select");
        string all=HeadImuExport.Export(folder,exports,null);
        using(var zip=ZipFile.OpenRead(all))
        {
            Func<string,string[]> entry=name=>{using(var reader=new StreamReader(zip.GetEntry(name).Open()))return reader.ReadToEnd().Split('\n').Where(line=>line.Length>0).ToArray();};
            Check(Path.GetFileName(all).StartsWith("head-imu_participant-0042_7-imu-export-") && String.Join(",",zip.Entries.Select(e=>e.FullName))=="head-imu_participant-0042_WE_FT-attempt-01.csv,head-imu_participant-0042_WE_MT-attempt-01.csv,index.csv,README.txt","Every started test gets its own file, with an index");
            Check(entry("head-imu_participant-0042_WE_FT-attempt-01.csv").Length==4,"The first test's file matches its single export");
            var open=entry("head-imu_participant-0042_WE_MT-attempt-01.csv");
            Check(open.Length==3 && open[1].Contains(",WE_MT,WE_MT-attempt-01,0,30000000,") && open[2].Contains(",31000000,"),"An unfinished test runs to the last complete row; the cut-off row is left out");
            var index=entry("index.csv");
            Check(index[0]==HeadImuExport.IndexColumns && index[1]=="0042,visit-9,7-imu-export,WE_FT,WE_FT-attempt-01,Completed,10000000,20000000,3,head-imu_participant-0042_WE_FT-attempt-01.csv,head-imu-LHR-TEST.csv" && index[2].Contains(",WE_MT-attempt-01,Started,30000000,,2,"),"The index lists each test with its interval, row count and file");
        }
        Check(File.ReadAllLines(Path.Combine(folder,"head-imu-LHR-TEST.csv")).Length==9 && Directory.GetFiles(exports,"*.pending").Length==0,"The recording's file is untouched and no partial export is left behind");
    }
    private static bool Throws<T>(Action action) where T:Exception{try{action();return false;}catch(T){return true;}}

    private static void CheckAnalysisScreen(string root)
    {
        var collection=new ParticipantCollection(Path.Combine(root,"analysis-screen"));
        string Add(string name,bool close,params JObject[] events)
        {
            string folder=Path.Combine(collection.Root,name);
            Directory.CreateDirectory(folder);
            File.WriteAllLines(Path.Combine(folder,"events.ndjson"),events.Select(e=>e.ToString(Newtonsoft.Json.Formatting.None)));
            if(close)File.WriteAllText(Path.Combine(folder,"session-summary.json"),"{\"schemaVersion\":\"elts.session-summary.v2\",\"complete\":true,\"error\":null}");
            collection.Import(folder,"7","shared-visit",TaskDataReview.Read(folder).ToString());
            using(var db=new CollectionSqlite(collection.DatabasePath))return db.Query("SELECT id FROM sessions WHERE directory=?",folder).Single()["id"];
        }
        string standard=Add("standard",true,Event("BlockMetadata",0),Event("BlockStarted",1),Event("BlockEnded",301));
        string flexible=Add("flexible",true,Event("BlockDurationChanged",0,new JObject{["developmentTiming"]=true}),Event("BlockMetadata",1),Event("BlockStarted",1),Event("BlockEnded",301));
        string interrupted=Add("interrupted",false,Event("BlockMetadata",0),Event("BlockStarted",1));
        string skipped=Add("skipped",true,Event("BlockSkipped",0));
        using(var db=new CollectionSqlite(collection.DatabasePath))
        {
            Dictionary<string,string> Row(string id)=>db.Query("SELECT analysisEligibility,analysisReason FROM task_results WHERE sessionId=?",id).Single();
            Check(Row(standard)["analysisEligibility"]=="Needs analysis","A standard interval requires independent offline analysis");
            Check(Row(flexible)["analysisReason"].Contains("flexible"),"A timing change before metadata excludes the interval");
            Check(Row(interrupted)["analysisReason"].Contains("closure"),"Incomplete recordings are excluded across attempts");
            Check(Row(skipped)["analysisReason"].Contains("skipped"),"A skipped attempt has its own exclusion reason");
            Check(db.Query("SELECT visitEligibility FROM visit_analysis").Single()["visitEligibility"]=="Partially excluded","Mixed visits retain their eligible-for-review recordings");
            collection.SetVerification(standard,"Passed","check-time","fixture");
            Check(Row(standard)["analysisEligibility"]=="Needs analysis","A passing checksum does not certify schemas, counts or timing");
            collection.SetVerification(standard,"Failed","check-time","fixture");
            Check(Row(standard)["analysisReason"].Contains("checksum") && db.Query("SELECT visitEligibility FROM visit_analysis").Single()["visitEligibility"]=="Excluded","A failed checksum immediately blocks the attempt, recording and visit");
        }
        using(var archive=ZipFile.OpenRead(collection.ExportResults()))
            foreach(int sheet in new[]{1,5})
                using(var xml=new StreamReader(archive.GetEntry("xl/worksheets/sheet"+sheet+".xml").Open()))
                    Check(xml.ReadToEnd().Contains("A recording file failed checksum verification."),"The workbook carries the same exclusion as SQL and Data");
    }
}
