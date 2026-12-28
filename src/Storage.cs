using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;
using System.Runtime.InteropServices;
using System.Text;

namespace AgentRelay {
 internal static class Json {
    static JavaScriptSerializer Codec(){ return new JavaScriptSerializer {MaxJsonLength=16000000,RecursionLimit=40}; }
    public static string Of(object value){return Codec().Serialize(value);}
    public static T Read<T>(string text){return Codec().Deserialize<T>(text);}
    public static void Save(string path,string text){
        var bytes=new UTF8Encoding(false).GetBytes(text);
        string tmp=Path.Combine(Path.GetDirectoryName(path),Guid.NewGuid().ToString("N")+".tmp");
        try{
            using(var f=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                f.Write(bytes,0,bytes.Length);f.Flush(true);
            }
            if(File.Exists(path))File.Replace(tmp,path,null);else File.Move(tmp,path);
        }finally{if(File.Exists(tmp)) File.Delete(tmp);}
    }
 }
 // The Windows inbox SQLite library. State, durable event cursor and mail commit together.
 internal sealed class Store: IDisposable {
    const string Dll="winsqlite3.dll";
    [DllImport(Dll,CharSet=CharSet.Unicode,ExactSpelling=true)] static extern int sqlite3_open16(string name,out IntPtr db);
    [DllImport(Dll,CharSet=CharSet.Unicode,ExactSpelling=true)] static extern int sqlite3_prepare16_v2(IntPtr db,string sql,int len,out IntPtr stmt,IntPtr tail);
    [DllImport(Dll,CharSet=CharSet.Unicode,ExactSpelling=true)] static extern int sqlite3_bind_text16(IntPtr s,int i,string text,int len,IntPtr destructor);
    [DllImport(Dll)] static extern IntPtr sqlite3_column_text16(IntPtr s,int i);
    [DllImport(Dll)] static extern IntPtr sqlite3_errmsg16(IntPtr db);
    [DllImport(Dll)] static extern int sqlite3_step(IntPtr s);
    [DllImport(Dll)] static extern int sqlite3_finalize(IntPtr s);
    [DllImport(Dll)] static extern int sqlite3_close(IntPtr db);
    IntPtr db;
    void Check(int result){if(result!=0)throw new IOException("SQLite "+result+" "+Marshal.PtrToStringUni(sqlite3_errmsg16(db)));}
    public Store(string root){
        Directory.CreateDirectory(root);
        Check(sqlite3_open16(Path.Combine(root,"relay.db"),out db));
        Run("PRAGMA journal_mode=WAL");Run("PRAGMA synchronous=FULL");Run("PRAGMA busy_timeout=3000");
        Run("CREATE TABLE IF NOT EXISTS snapshot(id INTEGER PRIMARY KEY, data TEXT NOT NULL)");
        Run("CREATE TABLE IF NOT EXISTS events(seq INTEGER PRIMARY KEY AUTOINCREMENT, data TEXT NOT NULL)");
        Run("CREATE TABLE IF NOT EXISTS mail(id TEXT PRIMARY KEY, recipient TEXT, data TEXT, exported INTEGER DEFAULT 0)");
        Run("CREATE TABLE IF NOT EXISTS replies(id TEXT PRIMARY KEY, input TEXT, data TEXT)");
        Run("CREATE TABLE IF NOT EXISTS usage(at INTEGER NOT NULL, agent TEXT NOT NULL, data TEXT NOT NULL)");
        Run("CREATE INDEX IF NOT EXISTS usage_agent_at ON usage(agent, at)");
    }
    public List<string> Run(string sql, params string[] args){
        var result=new List<string>(); IntPtr stmt;
        Check(sqlite3_prepare16_v2(db,sql,-1,out stmt,IntPtr.Zero));
        try{
            for(int i=0;i<args.Length;i++)Check(sqlite3_bind_text16(stmt,i+1,args[i],-1,new IntPtr(-1)));
            int rc;
            while((rc=sqlite3_step(stmt))==100)result.Add(Marshal.PtrToStringUni(sqlite3_column_text16(stmt,0)));
            if(rc!=101)Check(rc);
            return result;
        }finally{sqlite3_finalize(stmt);}
    }
    public void Dispose(){if(db!=IntPtr.Zero){sqlite3_close(db);db=IntPtr.Zero;}}
 }
}
