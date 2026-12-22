using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
#if COROXY_UNIX
using System.Text.Json;
#else
using System.Web.Script.Serialization;
#endif

namespace Coroxy {
  // JSON and SQLite both deliver small scalar records. Missing and explicit zero differ.
  sealed class Row:Dictionary<string,object> {
    public Row(){}
    public Row(IDictionary<string,object> src):base(src){}
    public static Row Of(params object[] fields){
      var r=new Row();
      for(int n=0;n<fields.Length;n+=2)r[(string)fields[n]]=fields[n+1];
      return r;
    }
    public object Get(string k){object v;return TryGetValue(k,out v)?v:null;}
    public string S(string k){return Get(k) as string;}
    public long? N(string k){
      var v=Get(k);
      if(!(v is int||v is long))return null;
      long n=Convert.ToInt64(v);
      return n>=0&&n<=9007199254740991?(long?)n:null;
    }
    public bool Yes(string k){return true.Equals(Get(k))||N(k)==1;}
    public Row Sub(string k){
      var x=Get(k) as IDictionary<string,object>;
      return x==null?new Row():new Row(x);
    }
#if COROXY_UNIX
    static Row Decode(JsonElement obj){
      var row=new Row();
      if(obj.ValueKind!=JsonValueKind.Object)return row;
      foreach(var field in obj.EnumerateObject()){
        var v=field.Value;
        switch(v.ValueKind){
          case JsonValueKind.String:row[field.Name]=v.GetString();break;
          case JsonValueKind.Number:if(v.TryGetInt64(out long n))row[field.Name]=n;break;
          case JsonValueKind.True:case JsonValueKind.False:row[field.Name]=v.GetBoolean();break;
          case JsonValueKind.Object:row[field.Name]=Decode(v);break;
        }
      }
      return row;
    }
    public static Row Parse(string text){
      if(text.Length>524288)throw new InvalidDataException();
      using var doc=JsonDocument.Parse(text);
      return Decode(doc.RootElement);
    }
#else
    public static JavaScriptSerializer Json(){return new JavaScriptSerializer{MaxJsonLength=524288,RecursionLimit=64};}
    public static Row Parse(string text){
      var d=Json().DeserializeObject(text) as IDictionary<string,object>;
      return d==null?new Row():new Row(d);
    }
#endif
    // Only compacted records can exceed the normal line budget. Drop the
    // replacement history before putting the record in the collector batch.
    public static Row Compaction(string text){
      const int limit=8388608;
      if(text.Length>limit)throw new InvalidDataException();
#if COROXY_UNIX
      using var doc=JsonDocument.Parse(text);
      var row=Decode(doc.RootElement);
#else
      var parser=Json();parser.MaxJsonLength=limit;
      var row=new Row((IDictionary<string,object>)parser.DeserializeObject(text));
#endif
      var p=row.Sub("payload");
      return Of("type","compacted","timestamp",row.S("timestamp"),"payload",
        Of("window_number",p.N("window_number"),"compaction_response_id",p.S("compaction_response_id"),
          "latest_token_usage_record",p.Sub("latest_token_usage_record")));
    }
  }

  // Use Windows SQLite for both the WAL writer and the read-only Codex catalog.
  sealed class Sql:IDisposable {
    const string dll="winsqlite3.dll";
    IntPtr db;
    internal IntPtr Handle{get{return db;}}
    readonly Dictionary<string,IntPtr> statements=new Dictionary<string,IntPtr>();
    [DllImport(dll)] static extern int sqlite3_open_v2(byte[] path,out IntPtr db,int flags,IntPtr vfs);
    [DllImport(dll)] static extern int sqlite3_busy_timeout(IntPtr db,int ms);
    [DllImport(dll)] static extern int sqlite3_close(IntPtr db);
    [DllImport(dll)] static extern int sqlite3_prepare_v2(IntPtr db,byte[] sql,int length,out IntPtr statement,IntPtr tail);
    [DllImport(dll)] static extern int sqlite3_step(IntPtr s);
    [DllImport(dll)] static extern int sqlite3_reset(IntPtr s);
    [DllImport(dll)] static extern int sqlite3_clear_bindings(IntPtr s);
    [DllImport(dll)] static extern int sqlite3_finalize(IntPtr s);
    [DllImport(dll)] static extern int sqlite3_changes(IntPtr db);
    [DllImport(dll)] static extern int sqlite3_bind_parameter_count(IntPtr s);
    [DllImport(dll)] static extern int sqlite3_bind_null(IntPtr s,int n);
    [DllImport(dll)] static extern int sqlite3_bind_text(IntPtr s,int n,byte[] v,int length,IntPtr destructor);
    [DllImport(dll)] static extern int sqlite3_bind_int64(IntPtr s,int n,long v);
    [DllImport(dll)] static extern int sqlite3_bind_double(IntPtr s,int n,double v);
    [DllImport(dll)] static extern int sqlite3_column_count(IntPtr s);
    [DllImport(dll)] static extern IntPtr sqlite3_column_name16(IntPtr s,int n);
    [DllImport(dll)] static extern int sqlite3_column_type(IntPtr s,int n);
    [DllImport(dll)] static extern long sqlite3_column_int64(IntPtr s,int n);
    [DllImport(dll)] static extern double sqlite3_column_double(IntPtr s,int n);
    [DllImport(dll)] static extern IntPtr sqlite3_column_text16(IntPtr s,int n);
    [DllImport(dll)] static extern int sqlite3_column_bytes16(IntPtr s,int n);
    static byte[] Utf(string text){return Encoding.UTF8.GetBytes(text+"\0");}
    static void Check(int rc){if(rc!=0)throw new IOException("SQLite "+rc);}
    public Sql(string path,bool readOnly=false){
      try{
        Check(sqlite3_open_v2(Utf(path),out db,readOnly?1:6,IntPtr.Zero));
        Check(sqlite3_busy_timeout(db,readOnly?200:3000));
        Run("PRAGMA trusted_schema=OFF");
        if(readOnly)Run("PRAGMA query_only=ON");
      }catch{Dispose();throw;}
    }
    static object Value(IntPtr s,int n){
      switch(sqlite3_column_type(s,n)){
        case 1:return sqlite3_column_int64(s,n);
        case 2:return sqlite3_column_double(s,n);
        case 3:var p=sqlite3_column_text16(s,n);int len=sqlite3_column_bytes16(s,n);
          return len>131072?null:Marshal.PtrToStringUni(p,len/2);
        default:return null;
      }
    }
    public int Run(string sql,params object[] values){Query(sql,values);return sqlite3_changes(db);}
    public Row One(string sql,params object[] values){
      var rows=Query(sql,values);return rows.Count>0?rows[0]:new Row();
    }
    public List<Row> Query(string sql,params object[] values){
      IntPtr s;
      if(!statements.TryGetValue(sql,out s)){
        Check(sqlite3_prepare_v2(db,Utf(sql),-1,out s,IntPtr.Zero));statements.Add(sql,s);
      }
      var list=new List<Row>();
      try{
        if(sqlite3_bind_parameter_count(s)!=values.Length)throw new InvalidOperationException("SQL parameter count");
        for(int n=0;n<values.Length;n++){
          var v=values[n];
          if(v==null)Check(sqlite3_bind_null(s,n+1));
          else if(v is string){var b=Utf((string)v);Check(sqlite3_bind_text(s,n+1,b,b.Length-1,new IntPtr(-1)));}
          else if(v is double)Check(sqlite3_bind_double(s,n+1,(double)v));
          else Check(sqlite3_bind_int64(s,n+1,Convert.ToInt64(v,CultureInfo.InvariantCulture)));
        }
        int rc;
        while((rc=sqlite3_step(s))==100){
          var row=new Row();
          for(int i=0;i<sqlite3_column_count(s);i++)row[Marshal.PtrToStringUni(sqlite3_column_name16(s,i))]=Value(s,i);
          list.Add(row);
        }
        if(rc!=101)Check(rc);
        return list;
      }finally{sqlite3_reset(s);sqlite3_clear_bindings(s);}
    }
    public void Transaction(Action work){
      Run("BEGIN IMMEDIATE");
      try{work();Run("COMMIT");}catch{Run("ROLLBACK");throw;}
    }
    public void Dispose(){
      foreach(var st in statements.Values)sqlite3_finalize(st);
      statements.Clear();if(db!=IntPtr.Zero){sqlite3_close(db);db=IntPtr.Zero;}
    }
  }
}
