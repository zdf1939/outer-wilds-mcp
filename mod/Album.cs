using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace OuterWildsMCP
{
    internal sealed partial class Voyage
    {
        internal readonly string Movies;
        private readonly Dictionary<string,JObject> items = new Dictionary<string,JObject>();
        private readonly Dictionary<string,string> cache = new Dictionary<string,string>();
        private readonly Queue<string> temporary = new Queue<string>();
        private long used;
        private VideoFile lastMovie;
        private static JObject Status(string status) => new JObject { ["status"]=status };
        private static bool Safe(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint)==0;

        private void LoadAlbum()
        {
            foreach (string path in Directory.EnumerateDirectories(Movies))
            {
                var id = Path.GetFileName(path);
                if (!Valid(id) || !Safe(path)) continue;
                var meta = Path.Combine(path,"video.json");
                if (!File.Exists(meta) || !Safe(meta)) continue;
                try { IndexMovie(JObject.Parse(File.ReadAllText(meta)),id); }
                catch (JsonException) { Failed=true; }
            }
            foreach (string path in Directory.EnumerateFiles(folder,"*.json"))
            {
                var id=Path.GetFileNameWithoutExtension(path);
                if (!Valid(id) || !Safe(path)) continue;
                try
                {
                    var item=JObject.Parse(File.ReadAllText(path));
                    if ((string)item["memory_id"]!=id) continue;
                    if (items.TryGetValue(id,out var movie)) movie.Merge(Pick(item,"saved","title","note"));
                    else if (File.Exists(ImageFile(id)) && Safe(ImageFile(id))) items[id]=item;
                }
                catch (JsonException) { Failed=true; }
            }
        }

        private string ImageFile(string id) => Path.Combine(folder,id+".jpg");
        private void IndexMovie(JObject meta,string id)
        {
            if ((string)meta["recording_id"]!=id || (string)meta["status"]!="ready") return;
            var item=(JObject)meta.DeepClone();
            item["memory_id"]=id;
            item["kind"]="recording";
            item["saved"]=false;
            if (item["created_utc"]==null) item["created_utc"]=DateTime.UtcNow.ToString("o");
            items[id]=item;
        }
        private void Refresh()
        {
            if (lastMovie != null && !lastMovie.Busy)
            {
                IndexMovie(lastMovie.Describe(),lastMovie.Id);
                lastMovie=null;
            }
        }
        internal void Track(VideoFile take) { Refresh(); lastMovie=take; }

        internal string MoviePath(string id)
        {
            if (!Valid(id) || !items.TryGetValue(id,out var item) || (string)item["kind"]!="recording") return null;
            string dir=Path.Combine(Movies,id), path=Path.Combine(dir,"recording.mp4");
            return File.Exists(path) && Safe(dir) && Safe(path) && new FileInfo(path).Length==(long)item["size_bytes"] ? path : null;
        }
        internal JObject Movie(string id,int? part)
        {
            Refresh();
            if (id==null) id=(string)Items().FirstOrDefault(x=>(string)x["kind"]=="recording")?["memory_id"];
            var path=MoviePath(id);
            return path==null ? Status("not_found") :
                VideoFile.ReadPart(Path.GetDirectoryName(path),(JObject)items[id].DeepClone(),part);
        }
        private bool Has(string id) => Valid(id) && items.ContainsKey(id);
        private IEnumerable<JObject> Items()
        {
            Refresh();
            return items.Values.OrderByDescending(x=>(DateTime)x["created_utc"]).ThenBy(x=>(string)x["memory_id"]);
        }
        private static JObject Summary(JObject v) => Pick(v,"memory_id","kind","source","created_utc","title","note",
            "saved","frame_ms","recording_id","duration_ms","size_bytes","session","request_id");

        private JObject Picture(string source,int? ms,string intent)
        {
            return JObject.FromObject(new { memory_id=Id(), kind="photo", source, frame_ms=ms, saved=false,
                session=Session, request_id=intent, created_utc=DateTime.UtcNow });
        }
        internal void Remember(JObject req,JObject reply)
        {
            var ids = new JArray();
            void AddImage(string image,string source,int? ms)
            {
                if (string.IsNullOrEmpty(image)) return;
                var item=Picture(source,ms,(string)req["intent_id"]);
                string id=(string)item["memory_id"];
                items[id]=item;
                cache[id]=image;
                ids.Add(id);
                temporary.Enqueue(id);
                used+=image.Length;
                while (temporary.Count>64 || used>24*1024*1024)
                {
                    var old=temporary.Dequeue();
                    used-=cache[old].Length;
                    cache.Remove(old);
                    if (!(bool)items[old]["saved"]) items.Remove(old);
                }
            }
            AddImage((string)reply["jpeg"],"screen",null);
            if (reply["frames"] is JArray frames)
                foreach (var f in frames)
                    AddImage((string)f["jpeg"], ((string)req["action"]=="burst" || (string)req["action"]=="photo") ? "scout" : "screen",(int?)f["ms"]);
            if (ids.Count>0) reply["media_ids"]=ids;
        }
        private string Image(string id)
        {
            if (cache.TryGetValue(id,out var cached)) return cached;
            var path=ImageFile(id);
            if (!File.Exists(path) || !Safe(path) || new FileInfo(path).Length>1450000) return null;
            return Convert.ToBase64String(File.ReadAllBytes(path));
        }
        private static string Thumbnail(string image)
        {
            var texture=new Texture2D(2,2,TextureFormat.RGB24,false);
            try
            {
                if (!texture.LoadImage(Convert.FromBase64String(image))) return null;
                var rt=RenderTexture.GetTemporary(texture.width,texture.height,0);
                var prev=RenderTexture.active;
                try { Graphics.Blit(texture,rt); return GameView.Capture(320,rt); }
                finally { RenderTexture.active=prev; RenderTexture.ReleaseTemporary(rt); }
            }
            finally { UnityEngine.Object.Destroy(texture); }
        }
        internal JObject Save(JObject item,JObject req,byte[] frame=null)
        {
            string id=(string)item["memory_id"];
            string dest=Path.Combine(folder,id+".json");
            var copy=(JObject)item.DeepClone();
            copy["saved"]=true;
            foreach (var k in new[]{"title","note"})
                if (!string.IsNullOrWhiteSpace((string)req[k])) copy[k]=req[k];
            if ((string)copy["kind"]=="photo" && !(bool)item["saved"])
            {
                var bytes=frame ?? Convert.FromBase64String(cache[id]);
                using (var output=new FileStream(ImageFile(id),FileMode.CreateNew,FileAccess.Write))
                    output.Write(bytes,0,bytes.Length);
            }
            var tmp=dest+"."+Id();
            File.WriteAllText(tmp,Summary(copy).ToString(Formatting.None));
            if (File.Exists(dest)) File.Replace(tmp,dest,null); else File.Move(tmp,dest);
            items[id]=copy;
            var response=Summary(copy);
            response["status"]="saved";
            return response;
        }
        internal JObject SaveFrame(JObject req,byte[] bytes)
        {
            var item=Picture("recording_frame",(int)req["frame_ms"],(string)req["intent_id"]);
            item["recording_id"]=req["memory_id"];
            return Save(item,req,bytes);
        }
        internal JObject Media(JObject req)
        {
            Refresh();
            var op=(string)req["op"];
            string id=(string)req["memory_id"];
            if (op=="album")
            {
                var kind=(string)req["kind"];
                var all=Items().Where(x=>kind=="all" || kind=="saved" && (bool)x["saved"] ||
                    kind=="temporary" && !(bool)x["saved"] && (string)x["kind"]=="photo" ||
                    kind=="recording" && (string)x["kind"]=="recording").ToList();
                string before=(string)req["before"];
                int skip=before==null ? 0 : all.FindIndex(x=>(string)x["memory_id"]==before)+1;
                if (before!=null && skip==0) return Status("cursor_expired");
                var page=all.Skip(skip).Take(Math.Min((int)req["limit"],20)).Select(Summary).ToList();
                var ids=new JArray();
                var thumbs=new JArray();
                int budget=1550000;
                if ((bool?)req["thumbnails"]==true)
                    foreach (var item in page)
                    {
                        if ((string)item["kind"]!="photo") continue;
                        var src=Image((string)item["memory_id"]);
                        if (src==null) continue;
                        string thumb=Thumbnail(src);
                        if (thumb==null || (budget-=thumb.Length)<0) break;
                        ids.Add(item["memory_id"]);
                        thumbs.Add(thumb);
                    }
                return new JObject { ["status"]="ok", ["items"]=new JArray(page), ["thumbnail_ids"]=ids,
                    ["thumbnails"]=thumbs, ["next_before"]=skip+page.Count<all.Count ? page.Last()["memory_id"] : null };
            }
            if (!Has(id)) return Status("not_found");
            var entry=items[id];
            if (op=="save") return Save(entry,req);
            if ((string)entry["kind"]=="recording") return Movie(id,null);
            var data=Summary(entry);
            data["jpeg"]=Image(id);
            data["status"]=(string)data["jpeg"]==null ? "not_found" : "ok";
            return data;
        }
    }

    public sealed partial class Bridge
    {
        private IEnumerator ExtractFrame(Job job,Voyage store)
        {
            var req=job.Request;
            var id=(string)req["memory_id"];
            var movie=store.Movie(id,null);
            var path=store.MoviePath(id);
            int ms=(int)req["frame_ms"];
            if (path==null || ms<0 || ms>=(int)movie["duration_ms"])
            {
                Complete(job,new { status=path==null ? "not_found" : "invalid_frame" });
                yield break;
            }
            string dst=Path.Combine(Path.GetDirectoryName(path),Voyage.Id()+".jpg");
            int frame=ms*(int)movie["fps"]/1000;
            var seek=(frame/(double)(int)movie["fps"]).ToString("F6",CultureInfo.InvariantCulture);
            var start=new ProcessStartInfo {
                FileName=Path.Combine(ModHelper.Manifest.ModFolderPath,"ffmpeg.exe"),
                UseShellExecute=false, CreateNoWindow=true,
                Arguments="-nostdin -loglevel error -n -ss "+seek+" -i \""+path+"\" -frames:v 1 -q:v 2 \""+dst+"\""
            };
            Process proc=null;
            try { proc=Process.Start(start); }
            catch (Exception ex) { Failed(job,ex); }
            if (proc==null) yield break;
            using (proc)
            {
                float deadline=Time.realtimeSinceStartup+8;
                while (!proc.HasExited && Time.realtimeSinceStartup<deadline) yield return null;
                try
                {
                    if (!proc.HasExited) { proc.Kill(); proc.WaitForExit(500); }
                    if (!IsPending(job) || store!=voyage || !File.Exists(dst) || proc.ExitCode!=0)
                        Complete(job,new { status="frame_unavailable" });
                    else Complete(job,store.SaveFrame(req,File.ReadAllBytes(dst)));
                }
                catch (Exception ex) { Failed(job,ex); }
                finally { try { File.Delete(dst); } catch (IOException) { } }
            }
        }
    }
}
