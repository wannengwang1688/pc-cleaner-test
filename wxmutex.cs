using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
public static class WxMutex {
 [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int ret);
 [DllImport("ntdll.dll")] static extern int NtQueryObject(IntPtr h, int cls, IntPtr buf, int len, out int ret);
 [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
 [DllImport("kernel32.dll")] static extern bool DuplicateHandle(IntPtr srcProc, IntPtr src, IntPtr dstProc, out IntPtr dst, uint access, bool inherit, uint options);
 [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
 [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
 [StructLayout(LayoutKind.Sequential)]
 struct Entry { public IntPtr Object; public IntPtr Pid; public IntPtr Handle; public uint GrantedAccess; public ushort Creator; public ushort TypeIndex; public uint Attrs; public uint Reserved; }
 static string QueryString(IntPtr h, int cls) {
   int len = 1024;
   while (len <= 65536) {
     IntPtr buf = Marshal.AllocHGlobal(len);
     try {
       int ret; int st = NtQueryObject(h, cls, buf, len, out ret);
       if (st == 0) {
         ushort slen = Marshal.ReadInt16(buf, 0) == 0 ? (ushort)0 : (ushort)Marshal.ReadInt16(buf, 0);
         IntPtr ptr = Marshal.ReadIntPtr(buf, IntPtr.Size);
         if (slen == 0 || ptr == IntPtr.Zero) return "";
         return Marshal.PtrToStringUni(ptr, slen / 2);
       }
       if (ret > len) { len = ret + 256; continue; }
       return null;
     } finally { Marshal.FreeHGlobal(buf); }
   }
   return null;
 }
 public static int CloseWeChatMutexes(int[] pids, List<string> log) {
   var pidSet = new HashSet<int>(pids);
   int len = 1 << 20; IntPtr buf = IntPtr.Zero; int closed = 0;
   try {
     while (true) {
       buf = Marshal.AllocHGlobal(len);
       int ret; int st = NtQuerySystemInformation(64, buf, len, out ret);
       if (st == 0) break;
       Marshal.FreeHGlobal(buf); buf = IntPtr.Zero;
       if (ret > len) { len = ret + (1 << 20); continue; }
       if (log != null) log.Add("NtQuerySystemInformation status=" + st.ToString("X8"));
       return -1;
     }
     long count = Marshal.ReadIntPtr(buf, 0).ToInt64();
     int entrySize = Marshal.SizeOf(typeof(Entry));
     IntPtr first = new IntPtr(buf.ToInt64() + IntPtr.Size * 2);
     var srcProcs = new Dictionary<int, IntPtr>();
     try {
       for (long i = 0; i < count; i++) {
         Entry e = (Entry)Marshal.PtrToStructure(new IntPtr(first.ToInt64() + i * entrySize), typeof(Entry));
         int pid = e.Pid.ToInt32();
         if (!pidSet.Contains(pid)) continue;
         IntPtr srcProc;
         if (!srcProcs.TryGetValue(pid, out srcProc)) { srcProc = OpenProcess(0x0040, false, pid); srcProcs[pid] = srcProc; }
         if (srcProc == IntPtr.Zero) continue;
         IntPtr dup;
         if (!DuplicateHandle(srcProc, e.Handle, GetCurrentProcess(), out dup, 0, false, 0x00000002)) continue;
         try {
           string type = QueryString(dup, 2);
           if (type != "Mutant") continue;
           string name = QueryString(dup, 1);
           if (name == null) continue;
           if (log != null && name.Length > 0) log.Add("mutant pid=" + pid + " handle=" + e.Handle.ToInt64().ToString("X") + " name=" + name);
           if (name.EndsWith("XWeChat_App_Instance_Identity_Mutex_Name") || name.EndsWith("XWeChat_XWEB_Instance_Identity_Mutex_Name") || name.EndsWith("_WeChat_App_Instance_Identity_Mutex_Name")) {
             IntPtr dup2;
             bool ok = DuplicateHandle(srcProc, e.Handle, GetCurrentProcess(), out dup2, 0, false, 0x00000001 | 0x00000002);
             if (ok) { CloseHandle(dup2); closed++; if (log != null) log.Add("CLOSED " + name); }
             else if (log != null) log.Add("close failed " + name + " err=" + Marshal.GetLastWin32Error());
           }
         } finally { CloseHandle(dup); }
       }
     } finally { foreach (var kv in srcProcs) if (kv.Value != IntPtr.Zero) CloseHandle(kv.Value); }
   } finally { if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf); }
   return closed;
 }
}
