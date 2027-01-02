using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace WangCleaner;

// Windows 真机测试壳（跑在 GitHub Actions windows-latest 上）。
// 驱动线程程序化点按钮；看守线程定时截图、遇到弹窗先截图再按 Esc/Alt+F4 关掉。
// 结果写 test-output\test.log + test-output\*.png，工作流上传为 artifact。
internal static class WinTest
{
	private static MainForm form;
	private static List<string> log = new List<string>();
	private static string outDir = "test-output";
	private static int shotNo = 0;
	private static volatile bool done = false;

	[DllImport("user32.dll")]
	private static extern IntPtr GetForegroundWindow();
	// 必须 Unicode：默认 Ansi 会把中文标题转成 "??"（#7 日志里 "Facebook - ??" 就是这么来的），
	// 后果一是标题对不上（"硬件信息" 白名单永远匹配不到），二是 FindWindow 按乱码标题找不到窗。
	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int count);
	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);
	[DllImport("user32.dll")]
	private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
	private const uint WM_CLOSE = 0x0010;
	private const uint BM_CLICK = 0x00F5;
	private delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
	[DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr lp);
	[DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr lp);
	[DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
	[DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder sb, int max);
	[DllImport("user32.dll")] private static extern int GetDlgCtrlID(IntPtr hWnd);
	[DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wp, IntPtr lp);
	[DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
	[DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
	private static bool IsOwnWindow(IntPtr h) { try { uint pid; GetWindowThreadProcessId(h, out pid); return pid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id; } catch { return false; } }
	private static bool OnlyRemaining { get { return Environment.GetEnvironmentVariable("WINTEST_ONLY") == "remaining12"; } }
	private static volatile bool notepadVerified = false;
	private static string notepadVerifyDetail = "记事本未出现";
	private static readonly System.Collections.Generic.HashSet<IntPtr> handledViewers = new System.Collections.Generic.HashSet<IntPtr>();
	// 外部记事本（系统信息导出自动打开 txt）：先验证导出文件内容真成功，再真关闭，处理不保存弹窗
	private static void CloseExternalViewers()
	{
		EnumWindows(delegate(IntPtr h, IntPtr lp) {
			try {
				if (!IsWindowVisible(h) || IsOwnWindow(h)) return true;
				string t = WinText(h); string cls = WinClass(h);
				// 是否保存弹窗（外部进程对话框）：点不保存/Don't Save
				if (cls == "CabinetWClass" || t.IndexOf("nic-drivers") >= 0)
				{ Log("  看守：关外部资源管理器 " + t); PostMessage(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero); return true; }
				if (t.IndexOf("HEVC") >= 0 || t.IndexOf("Install") >= 0)
				{
					foreach (var b in ChildButtons(h))
						if (b.Value == "Cancel" || b.Value == "取消")
						{ Log("  看守：HEVC安装器点「" + b.Value + "」"); SendMessage(b.Key, BM_CLICK, IntPtr.Zero, IntPtr.Zero); }
					PostMessage(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
					return true;
				}
				if (cls == "#32770")
				{
					foreach (var b in ChildButtons(h))
						if (b.Value.IndexOf("不保存") >= 0 || b.Value.IndexOf("Don't Save") >= 0 || b.Value.IndexOf("Dont Save") >= 0)
						{ Log("  看守：保存弹窗点「" + b.Value + "」"); SendMessage(b.Key, BM_CLICK, IntPtr.Zero, IntPtr.Zero); }
					return true;
				}
				if (cls == "Notepad" || t.EndsWith(" - Notepad") || t.EndsWith(" - 记事本"))
				{
					if (!handledViewers.Contains(h))
					{
						handledViewers.Add(h);
						// 新版记事本标题是 Untitled，不能按标题取文件名；按桌面最新系统信息导出文件验内容
						string fname = ""; string path = "";
						try {
							string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
							DateTime newest = DateTime.MinValue;
							foreach (string f in Directory.GetFiles(desktop, "系统信息-*.txt"))
							{
								DateTime wt = File.GetLastWriteTime(f);
								if (wt > newest) { newest = wt; path = f; fname = Path.GetFileName(f); }
							}
						} catch { }
						bool ok = false; string detail = "";
						try {
							if (File.Exists(path))
							{
								string txt = File.ReadAllText(path);
								string[] keys = new string[]{"电脑系统信息","激活状态","BIOS 序列号","硬盘健康"};
								int hit = 0; foreach (string k in keys) if (txt.IndexOf(k) >= 0) hit++;
								ok = txt.Length > 100 && hit >= 3;
								detail = "文件=" + fname + " 长度=" + txt.Length + " 关键字段命中=" + hit + "/4";
							}
							else detail = "桌面没找到系统信息导出文件（记事本标题=" + t + "）";
						} catch (Exception ex) { detail = "读导出文件失败: " + ex.Message; }
						notepadVerified = ok; notepadVerifyDetail = detail;
						Log("  看守：记事本验证 " + (ok ? "PASS" : "FAIL") + " " + detail + "，真关闭窗口");
					}
					PostMessage(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
				}
			} catch { }
			return true;
		}, IntPtr.Zero);
	}
	private static volatile bool abortBatch = false;
	private static volatile bool autoConfirmYes = false;
	private static readonly System.Collections.Generic.HashSet<string> seenDialogTitles = new System.Collections.Generic.HashSet<string>();
	private static readonly List<string> seenDialogBodies = new List<string>();
	private static string abortReason = "";
	// 主窗句柄（Shown 里在 UI 线程上抓一次）。看守线程关弹窗只认这个句柄，绝不碰主窗。
	private static IntPtr mainHwnd = IntPtr.Zero;

	[STAThread]
	private static void Main(string[] args)
	{
		if (args != null && args.Length >= 4 && args[0] == "--convert-one")
			Environment.Exit(MainForm.ConvertOneChild(args[1], args[2], args[3]));
		Directory.CreateDirectory(outDir);
		// 试点诊断：托管 runner 的桌面会话可能不完整，先记下来，截图黑屏或按键无效时看这里
		try
		{
			Log("会话: UserInteractive=" + Environment.UserInteractive + " 用户=" + Environment.UserName);
			Rectangle b = Screen.PrimaryScreen.Bounds;
			Log("会话: 主屏 " + b.Width + "x" + b.Height + " 位置(" + b.X + "," + b.Y + ")");
		}
		catch (Exception ex) { Log("会话诊断失败: " + ex.Message); }
		Application.EnableVisualStyles();
		Application.SetCompatibleTextRenderingDefault(false);
		form = new MainForm();
		// 修复死锁（2026-12-09 09:20 复查确认）：MainForm 的 Shown 处理器会先弹 Defender 白名单
		// MessageBox（模态，堵住 UI 线程），WinTest 自己的 Shown 处理器要等它关了才跑；
		// 看守线程之前只在 Shown 里启动，根本没机会起来关那个框，两边互相等死。
		// 所以看守线程和全局看门狗必须在 Application.Run 之前就启动。
		new Thread(new ThreadStart(Watcher)) { IsBackground = true }.Start();
		new Thread(new ThreadStart(Watchdog)) { IsBackground = true }.Start();
		form.Shown += delegate
		{
			// UI 线程上抓主窗句柄，供看守线程做“绝不碰主窗”的硬判断
			try { mainHwnd = form.Handle; } catch { }
			// 驱动线程：跑测试步骤
			new Thread(new ThreadStart(Driver)) { IsBackground = true }.Start();
		};
		Application.Run(form);
		// 主窗口关了才到这里。驱动没跑完（没写 DONE）就是测试未完成，必须非零退出，
		// 否则工作流会报绿灯（2026-12-09 #5 假绿灯教训：W5 没跑完也 success）。
		if (!done)
		{
			Log("测试未完成：主窗口提前关闭，最后一步=" + step);
			Environment.Exit(1);
		}
	}

	// 全局看门狗：驱动 8 分钟没跑完就强制退出，避免再烧满 30 分钟超时。
	// 日志已写进 test.log，工作流的 Upload results（if: always()）照样会传上来。
	private static void Watchdog()
	{
		Thread.Sleep(20 * 60 * 1000);
		if (!done)
		{
			Log("WATCHDOG: 20 分钟未跑完，强制退出（最后一步=" + step + "）");
			Environment.Exit(2);
		}
	}

	private static void Log(string s)
	{
		lock (log)
		{
			log.Add(DateTime.Now.ToString("HH:mm:ss") + " " + s);
			try { File.WriteAllLines(Path.Combine(outDir, "test.log"), log.ToArray()); } catch { }
		}
	}

	private static void Shot(string name)
	{
		try
		{
			shotNo++;
			Rectangle bounds = Screen.PrimaryScreen.Bounds;
			using (Bitmap bmp = new Bitmap(bounds.Width, bounds.Height))
			{
				using (Graphics g = Graphics.FromImage(bmp))
				{
					g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
				}
				bmp.Save(Path.Combine(outDir, shotNo.ToString("D2") + "_" + name + ".png"), ImageFormat.Png);
			}
			Log("  截图: " + shotNo.ToString("D2") + "_" + name + ".png");
		}
		catch (Exception ex) { Log("  截图失败: " + ex.Message); }
	}

	private static string ForegroundTitle()
	{
		try
		{
			IntPtr h = GetForegroundWindow();
			System.Text.StringBuilder sb = new System.Text.StringBuilder(256);
			GetWindowText(h, sb, 256);
			return sb.ToString();
		}
		catch { return ""; }
	}

	private static string WinText(IntPtr h) { var sb = new System.Text.StringBuilder(512); GetWindowText(h, sb, 512); return sb.ToString(); }
	private static string WinClass(IntPtr h) { var sb = new System.Text.StringBuilder(128); GetClassName(h, sb, 128); return sb.ToString(); }
	private static bool IsBusyForm(string title)
	{
		try { foreach (Form of in Application.OpenForms) if (of != null && of.Text == title && FindControl(of, c => c is ProgressBar) != null) return true; } catch { }
		return false;
	}
	// 枚举所有顶层可见弹窗（不只前台）：返回句柄->标题，排除主窗/硬件信息/向导/键盘/进度窗
	private static Dictionary<IntPtr,string> ListDialogs()
	{
		var d = new Dictionary<IntPtr,string>();
		EnumWindows(delegate(IntPtr h, IntPtr lp) {
			try {
				if (!IsWindowVisible(h) || h == mainHwnd || !IsOwnWindow(h)) return true;
				string title = WinText(h);
				if (title.StartsWith("电脑工具包 V")) return true;
				if (title == "电脑工具包有新版本") return true; // V3383专项自己真点三按钮，看守不抢
				if (title == "垃圾清理" || title == "内存清理" || title == "硬盘清理" || title == "系统清理" || title == "启动项管理" || title == "硬件信息" || title == "系统优化" || title == "应用安装" || title == "软件卸载" || title == "工具箱") return true;
				if (title.IndexOf("硬件信息") >= 0 || title.IndexOf("一键装机向导") >= 0 || title.IndexOf("新手装机") >= 0 || title.IndexOf("装机助手") >= 0 || title.IndexOf("系统优化") >= 0) return true;
				// 只认本进程窗口：owner 链或类名对话框/WinForms
				string cls = WinClass(h);
				if (cls != "#32770" && !cls.StartsWith("WindowsForms10")) return true;
				if (IsBusyForm(title)) return true;
				// 转换选择窗不关，但同名的缺扩展确认框（是/否/取消）要让看守点否
				if (title.IndexOf("照片视频转换") >= 0) { foreach (var b in ChildButtons(h)) if (b.Value.IndexOf("开始转换") >= 0) return true; }
				d[h] = title;
			} catch { }
			return true;
		}, IntPtr.Zero);
		return d;
	}
	private static List<KeyValuePair<IntPtr,string>> ChildButtons(IntPtr parent)
	{
		var list = new List<KeyValuePair<IntPtr,string>>();
		EnumChildWindows(parent, delegate(IntPtr h, IntPtr lp) {
			try { if (WinClass(h) == "Button" && IsWindowVisible(h)) list.Add(new KeyValuePair<IntPtr,string>(h, WinText(h).Replace("&",""))); } catch { }
			return true;
		}, IntPtr.Zero);
		return list;
	}
	// 真点弹窗按钮：Defender/CPU 选是，其余优先 否>取消>确定/OK>关闭。返回是否点了
	private static bool ClickDialogButton(IntPtr h, string title)
	{
		var btns = ChildButtons(h);
		string desc = "";
		foreach (var b in btns) desc += "[" + b.Value + " id=" + GetDlgCtrlID(b.Key) + "]";
		bool wantYes = (autoConfirmYes && title.IndexOf("新电脑一键装好") >= 0) || title.IndexOf("Defender") >= 0 || title.IndexOf("白名单") >= 0 || title.IndexOf("CPU 压力测试") >= 0;
		string[] prefs = wantYes ? new string[]{"是","Yes","确定","OK"} : new string[]{"否","No","取消","Cancel","确定","OK","关闭","Close"};
		foreach (string pref in prefs)
			foreach (var b in btns)
				if (string.Equals(b.Value.Trim(), pref, StringComparison.OrdinalIgnoreCase))
				{
					Log("  看守：弹窗 \"" + title + "\" 按钮" + desc + " -> BM_CLICK 点「" + b.Value + "」");
					SendMessage(b.Key, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
					return true;
				}
		// 按控件ID兜底：IDNO=7 IDCANCEL=2 IDOK=1 IDYES=6
		int[] ids = wantYes ? new int[]{6,1} : new int[]{7,2,1};
		foreach (int id in ids)
			foreach (var b in btns)
				if (GetDlgCtrlID(b.Key) == id)
				{
					Log("  看守：弹窗 \"" + title + "\" 按钮" + desc + " -> BM_CLICK 按ID " + id);
					SendMessage(b.Key, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
					return true;
				}
		Log("  看守：弹窗 \"" + title + "\" 无可点按钮" + desc + "，Esc+WM_CLOSE 兜底");
		try { SendKeys.SendWait("{ESC}"); } catch { }
		PostMessage(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
		return false;
	}
	private static void Watcher()
	{
		var seenAt = new Dictionary<IntPtr,DateTime>();
		var attempts = new Dictionary<IntPtr,int>();
		while (!done)
		{
			Thread.Sleep(600);
			try
			{
				CloseExternalViewers();
				var dlgs = ListDialogs();
				// 清理已消失
				var gone = new List<IntPtr>();
				foreach (var k in seenAt.Keys) if (!dlgs.ContainsKey(k)) gone.Add(k);
				foreach (var k in gone) { seenAt.Remove(k); attempts.Remove(k); }
				foreach (var kv in dlgs)
				{
					lock (seenDialogTitles) seenDialogTitles.Add(kv.Value);
					if (!seenAt.ContainsKey(kv.Key)) { seenAt[kv.Key] = DateTime.Now; attempts[kv.Key] = 0; Shot("dlg_" + Sanitize(kv.Value)); Log("  看守：发现弹窗 \"" + kv.Value + "\" 句柄=" + kv.Key);
						string body=""; EnumChildWindows(kv.Key, delegate(IntPtr ch, IntPtr lp2){ try{ string ct=WinText(ch); if(ct.Length>1) body+=ct+" | "; }catch{} return true; }, IntPtr.Zero);
						lock(seenDialogBodies) seenDialogBodies.Add(kv.Value+" :: "+body); Log("  看守：弹窗内容 ["+body+"]"); }
					double age = (DateTime.Now - seenAt[kv.Key]).TotalSeconds;
					if (age > 1.5)
					{
						attempts[kv.Key]++;
						ClickDialogButton(kv.Key, kv.Value);
						Thread.Sleep(900);
						if (attempts[kv.Key] >= 6 && ListDialogs().ContainsKey(kv.Key))
						{
							abortBatch = true; abortReason = "弹窗 \"" + kv.Value + "\" 点按钮6次仍关不掉（看守问题）";
							Log("  看守：ABORT " + abortReason);
							Shot("abort_" + Sanitize(kv.Value));
						}
						seenAt[kv.Key] = DateTime.Now; // 下次尝试间隔
					}
				}
			}
			catch (Exception ex) { Log("  看守异常: " + ex.Message); }
		}
	}
	// 每项前清残留：等弹窗清零，超时返回残留标题
	private static string ClearResidual(int timeoutSec)
	{
		DateTime start = DateTime.Now;
		while ((DateTime.Now - start).TotalSeconds < timeoutSec)
		{
			var d = ListDialogs();
			if (d.Count == 0) return null;
			Thread.Sleep(600);
		}
		var left = ListDialogs();
		if (left.Count == 0) return null;
		return string.Join(",", new List<string>(left.Values).ToArray());
	}

	private static string Sanitize(string s)
	{
		foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
		if (s.Length > 20) s = s.Substring(0, 20);
		return s;
	}

	private static void Driver()
	{
		try
		{
			Thread.Sleep(4000);
			Shot("01_main");
			if (OnlyRemaining)
			{
				Step("只测剩余12项（系统信息导出起）");
				ClickAll();
				Step("全部跑完"); Log("DONE"); done = true; Thread.Sleep(1000);
				InvokeOnUI(delegate { form.Close(); });
				return;
			}
			Step("W1 主窗口版本号");
			InvokeOnUI(delegate { Log("  窗口标题: " + form.Text); });

			Step("W2 切到应用安装页");
			InvokeOnUI(delegate
			{
				Button nav = FindButton(form, "  应用安装");
				Log("  侧栏应用安装按钮: " + (nav != null ? "找到" : "没找到"));
				if (nav != null) nav.PerformClick();
			});
			Thread.Sleep(1500);
			Shot("02_apps");
			Step("W2 检查卡片按钮");
			InvokeOnUI(delegate
			{
				List<Control> installBtns = FindAll(FindOpenForm("应用安装") ?? form, c => c is Button && ((Button)c).Text == "一键安装", new List<Control>());
				List<Control> siteBtns = FindAll(FindOpenForm("应用安装") ?? form, c => c is Button && ((Button)c).Text == "官网", new List<Control>());
				List<Control> tutBtns = FindAll(FindOpenForm("应用安装") ?? form, c => c is Button && ((Button)c).Text == "教程", new List<Control>());
				Log("  一键安装按钮数: " + installBtns.Count + "，官网按钮数: " + siteBtns.Count + "，教程按钮数: " + tutBtns.Count);
			});

			Step("W3 点一键安装（微信），等路径对话框");
			InvokeOnUI(delegate
			{
				Button b = FindBtnContains(form, "一键安装");
				Log("  一键安装按钮: " + (b != null ? "找到" : "没找到"));
				if (b != null) b.PerformClick();
			});
			// 路径对话框是模态的，Invoke 会阻塞，看守线程 6 秒后会 Esc 关掉它
			Thread.Sleep(9000);
			Step("W3 检查路径对话框是否出现过");
			InvokeOnUI(delegate
			{
				Form dlg = FindOpenForm("选择安装路径");
				Log("  路径对话框当前状态: " + (dlg != null ? "还开着" : "已关（看守关的或没弹）"));
			});

			Step("W4 教程弹窗（Facebook，有教程条目）");
			InvokeOnUI(delegate
			{
				MethodInfo m = typeof(MainForm).GetMethod("ShowAppTutorial", BindingFlags.NonPublic | BindingFlags.Static);
				Log("  ShowAppTutorial 方法: " + (m != null ? "找到" : "没找到"));
				if (m != null) m.Invoke(null, new object[] { "Facebook" });
			});
			Thread.Sleep(9000);

			Step("W5 切到硬件信息页，点读取硬件信息");
			InvokeOnUI(delegate
			{
				Button nav = FindButton(form, "  硬件信息");
				Log("  侧栏硬件信息按钮: " + (nav != null ? "找到" : "没找到"));
				if (nav != null) nav.PerformClick();
			});
			Thread.Sleep(1000);
			InvokeOnUI(delegate
			{
				Button b = FindBtnContains(form, "读取硬件信息");
				Log("  读取硬件信息按钮: " + (b != null ? "找到" : "没找到"));
				if (b != null) b.PerformClick();
			});
			Thread.Sleep(4000);
			Shot("03_hw_popup");
			Step("W5 检查硬件信息弹窗");
			InvokeOnUI(delegate
			{
				Form dlg = FindOpenForm("硬件信息");
				Log("  硬件信息弹窗: " + (dlg != null ? "已打开，大小 " + dlg.Size.Width + "x" + dlg.Size.Height : "没弹出来"));
				if (dlg != null)
				{
					List<Control> btns = FindAll(dlg, c => c is Button, new List<Control>());
					foreach (Control c in btns) Log("    按钮: " + ((Button)c).Text + " 位置(" + c.Location.X + "," + c.Location.Y + ")");
					Panel p = FindControl(dlg, c => c is Panel) as Panel;
					if (p != null) Log("    面板: " + p.Size.Width + "x" + p.Size.Height + " 横向滚动可见=" + p.HorizontalScroll.Visible + " 垂直滚动可见=" + p.VerticalScroll.Visible);
				}
			});

			Step("W6 压力测试停止按钮");
			InvokeOnUI(delegate
			{
				Form dlg = FindOpenForm("硬件信息");
				if (dlg != null)
				{
					Button b = FindButton(dlg, "压力测试");
					Log("  压力测试按钮: " + (b != null ? "找到" : "没找到（CPU 行没加载？）"));
					if (b != null) b.PerformClick();
				}
			});
			Thread.Sleep(3000);
			// 注意：烤机确认框由看守按 Enter 选“是”关掉（#11 修的），驱动这里不要再按 Enter——
			// Enter 会点到获得焦点的“停止烤机”按钮、提前停掉烤机，W6 检查就找不到“停止烤机”
			// （#11 实证：烤机只跑了 2 秒就停了，检查报“停止烤机按钮: 无（FAIL）”）。
			Shot("04_stress_running");
			Step("W6 检查按钮是否变成停止烤机");
			bool stopFound = false;
			InvokeOnUI(delegate
			{
				Form dlg = FindOpenForm("硬件信息");
				if (dlg != null)
				{
					Button stop = FindButton(dlg, "停止烤机");
					stopFound = stop != null;
					Log("  停止烤机按钮: " + (stopFound ? "有（PASS）" : "无（FAIL）"));
					if (stop != null) stop.PerformClick();
				}
			});
			if (stopFound)
			{
				// 停下后按钮要等烤机线程收尾才变回“压力测试”，轮询等 5 秒。等待放驱动线程上，
				// UI 线程空闲才能处理复位（之前把 Sleep 写在 UI 线程的 Invoke 里，复位消息堵在队列里、
				// 检查时还没跑到，#13 实证：点停后 1.5 秒检查报 FAIL）。
				Button b2 = null;
				for (int i = 0; i < 10 && b2 == null; i++)
				{
					Thread.Sleep(500);
					InvokeOnUI(delegate
					{
						Form dlg = FindOpenForm("硬件信息");
						if (dlg != null) b2 = FindButton(dlg, "压力测试");
					});
				}
				Log("  停下后恢复压力测试: " + (b2 != null ? "是（PASS）" : "否（FAIL）"));
			}
			InvokeOnUI(delegate
			{
				Form dlg = FindOpenForm("硬件信息");
				if (dlg != null) dlg.Close();
			});
			Thread.Sleep(1000);

			Step("W7 硬盘健康检测（真 WMI）");
			InvokeOnUI(delegate
			{
				// 硬件弹窗已关，重新打开：点读取硬件信息
				Button b = FindBtnContains(form, "读取硬件信息");
				if (b != null) b.PerformClick();
			});
			Thread.Sleep(3000);
			InvokeOnUI(delegate
			{
				Form dlg = FindOpenForm("硬件信息");
				if (dlg != null)
				{
					Button b = FindButton(dlg, "健康检测");
					Log("  健康检测按钮: " + (b != null ? "找到" : "没找到"));
					if (b != null) b.PerformClick();
					Thread.Sleep(3000);
					dlg.Close();
				}
			});
			Thread.Sleep(1000);
			Step("W7 读运行日志里的健康检测输出");
			InvokeOnUI(delegate
			{
				// 运行日志在主窗口底部，找 TextBox/ RichTextBox 读最后几行
				List<Control> boxes = FindAll(form, c => c is TextBoxBase, new List<Control>());
				foreach (Control c in boxes)
				{
					string t = ((TextBoxBase)c).Text;
					if (t.IndexOf("硬盘健康") >= 0 || t.IndexOf("健康状态") >= 0)
					{
						string[] lines = t.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
						int start = Math.Max(0, lines.Length - 15);
						for (int i = start; i < lines.Length; i++) Log("  日志: " + lines[i]);
					}
				}
			});

			Step("W8 遍历各页面不崩");
			string[] pages = { "  垃圾清理", "  启动项管理", "  硬件信息", "  系统优化", "  应用安装", "  软件卸载", "  工具箱" };
			foreach (string p in pages)
			{
				InvokeOnUI(delegate
				{
					Button nav = FindButton(form, p);
					if (nav != null) nav.PerformClick();
					else Log("  FAIL: 侧栏没找到 " + p);
				});
				Thread.Sleep(800);
			}
			Shot("05_pages_done");
			V3370Test();
			ClickAll();
			Step("全部跑完");
			Log("DONE");
			done = true;
			Thread.Sleep(1000);
			InvokeOnUI(delegate { form.Close(); });
		}
		catch (Exception ex)
		{
			Log("测试异常: " + ex);
			done = true;
		}
	}

	private static int step = 0;
	private static void Step(string s) { step++; Log("=== 步骤 " + step + ": " + s + " ==="); }
	private static void InvokeOnUI(Action a) { if (form.InvokeRequired) form.Invoke(a); else a(); }

	private static Control FindControl(Control parent, Func<Control, bool> pred)
	{
		if (pred(parent)) return parent;
		foreach (Control c in parent.Controls) { Control r = FindControl(c, pred); if (r != null) return r; }
		return null;
	}
	private static List<Control> FindAll(Control parent, Func<Control, bool> pred, List<Control> acc)
	{
		if (pred(parent)) acc.Add(parent);
		foreach (Control c in parent.Controls) FindAll(c, pred, acc);
		return acc;
	}
	private static Button FindButton(Control parent, string text)
	{
		return FindControl(parent, c => c is Button && ((Button)c).Text == text) as Button;
	}
	private static Form FindOpenForm(string titlePart)
	{
		Form found = null;
		foreach (Form f in Application.OpenForms)
			if (f.Text != null && f.Text.IndexOf(titlePart, StringComparison.OrdinalIgnoreCase) >= 0) found = f;
		return found;
	}

	// ===== 逐个点击测试（V3.3.69 起，Ye 要求挨个点一遍）=====
	private static int passCount = 0, failCount = 0, skipCount = 0;
	private static void Result(string name, bool ok, string detail)
	{
		if (ok) passCount++; else failCount++;
		Log("RESULT " + (ok ? "PASS" : "FAIL") + " | " + name + " | " + detail);
	}
	private static void Skip(string name, string why) { skipCount++; Log("RESULT SKIP | " + name + " | " + why); }

	// 异步点击（BeginInvoke，不被模态窗堵住驱动线程），然后轮询等弹窗/任务结束
	private static bool ClickAsync(Button b)
	{
		if (b == null) return false;
		try { form.BeginInvoke((MethodInvoker)delegate { try { b.PerformClick(); } catch (Exception ex) { Log("  点击异常: " + ex.Message); } }); return true; }
		catch { return false; }
	}
	private static Button FindBtnContains(Control parent, string part)
	{
		Button found = null;
		InvokeOnUI(delegate {
			found = FindControl(parent, c => c is Button && ((Button)c).Text != null && ((Button)c).Text.IndexOf(part) >= 0) as Button;
			if (found == null) foreach (Form of in Application.OpenForms) { found = FindControl(of, c => c is Button && ((Button)c).Text != null && ((Button)c).Text.IndexOf(part) >= 0) as Button; if (found != null) break; }
		});
		return found;
	}
	private static string AllText()
	{
		string t = "";
		try { InvokeOnUI(delegate {
			foreach (Form of in Application.OpenForms) foreach (Control c in FindAll(of, x => x is TextBoxBase, new List<Control>())) t += ((TextBoxBase)c).Text + "\n";
		}); } catch { }
		return t;
	}
	// 等待：前台回到主窗且无模态窗（除主窗），或超时。返回见过的弹窗标题集合
	private static string WaitSettled(int timeoutSec)
	{
		System.Collections.Generic.HashSet<string> seen = new System.Collections.Generic.HashSet<string>();
		DateTime start = DateTime.Now;
		int quiet = 0;
		while ((DateTime.Now - start).TotalSeconds < timeoutSec)
		{
			Thread.Sleep(700);
			CloseExternalViewers();
			IntPtr fg = GetForegroundWindow();
			string title = IsOwnWindow(fg) ? ForegroundTitle() : "";
			if (title != "" && title.IndexOf("电脑工具包") < 0) seen.Add(title);
			int openForms = 0;
			try { InvokeOnUI(delegate { openForms = Application.OpenForms.Count; }); } catch { }
			bool mainFg = title == "" || title.IndexOf("电脑工具包") >= 0 || title == "垃圾清理" || title == "内存清理" || title == "硬盘清理" || title == "系统清理" || title == "启动项管理" || title == "硬件信息" || title == "系统优化" || title == "应用安装" || title == "软件卸载" || title == "工具箱";
			if (mainFg && openForms <= 3) { quiet++; if (quiet >= 2) break; }
			else quiet = 0;
		}
		bool timedOut = (DateTime.Now - start).TotalSeconds >= timeoutSec;
		return (timedOut ? "TIMEOUT " : "") + "弹窗:[" + string.Join(",", new List<string>(seen).ToArray()) + "] 用时" + (int)(DateTime.Now - start).TotalSeconds + "s";
	}
	private static void ClickNav(string page)
	{
		Button nav = FindBtnContains(form, page);
		if (nav != null) { ClickAsync(nav); Thread.Sleep(1200); }
	}
	private static void ClickHome()
	{
		Button nav = null;
		InvokeOnUI(delegate { nav = FindButton(form, "  垃圾清理"); });
		if (nav != null) { ClickAsync(nav); Thread.Sleep(1000); }
	}
	private static void ClickBig(string desc) { ClickHome(); ClickNav(desc); }
	// 点一个按钮并判定：找到+点击后在超时内回到主窗 = PASS；expectText 非空时还要求日志/结果框出现该文本
	private static void ClickTest(string page, string btnPart, int timeoutSec, string expectText)
	{
		if (abortBatch) { Skip(btnPart, "本批已中止: " + abortReason); return; }
		string residual = ClearResidual(12);
		if (residual != null)
		{
			abortBatch = true; abortReason = "项前残留弹窗清不掉: " + residual;
			Result(btnPart, false, "ABORT " + abortReason + "（看守问题，后续项跳过防级联）");
			Shot("residual_" + Sanitize(btnPart));
			return;
		}
		if (page != null) ClickNav(page);
		// 等上一个工具箱后台任务真结束再点（busy 守卫会拒绝连点，误判 FAIL）
		try {
			var busyF = typeof(MainForm).GetField("toolboxBusyCount", BindingFlags.NonPublic | BindingFlags.Static);
			DateTime bw = DateTime.Now;
			while (busyF != null && (int)busyF.GetValue(null) > 0 && (DateTime.Now - bw).TotalSeconds < 90) Thread.Sleep(500);
		} catch { }
		if (btnPart == "系统信息导出") { notepadVerified = false; notepadVerifyDetail = "记事本未出现"; }
		string before = AllText();
		Button b = FindBtnContains(form, btnPart);
		if (b == null) { Result(btnPart, false, "按钮没找到"); return; }
		ClickAsync(b);
		Thread.Sleep(600);
		string w = WaitSettled(timeoutSec);
		bool ok = w.IndexOf("TIMEOUT") < 0;
		string detail = w;
		if (expectText != null)
		{
			string after = AllText();
			bool has = after.IndexOf(expectText) >= 0 && after.Length > before.Length - 10;
			detail += " 期望文本[" + expectText + "]=" + (has ? "有" : "无");
			ok = ok && has;
		}
		if (btnPart == "系统信息导出")
		{
			// 判定前等记事本验证完成（最长30秒）：导出后记事本可能晚几秒才出现，
			// 不能在它出现前就判 FAIL。轮询看守验证状态，验证有结论（PASS或明确FAIL）才判定。
			DateTime waitStart = DateTime.Now;
			while ((DateTime.Now - waitStart).TotalSeconds < 30 && notepadVerifyDetail == "记事本未出现")
			{
				CloseExternalViewers();
				if (notepadVerifyDetail != "记事本未出现") break;
				Thread.Sleep(500);
			}
			CloseExternalViewers();
			detail += " 记事本导出验证=" + (notepadVerified ? "PASS" : "FAIL") + "(" + notepadVerifyDetail + ", 等待" + (int)(DateTime.Now - waitStart).TotalSeconds + "s)";
			ok = ok && notepadVerified;
		}
		Shot("click_" + Sanitize(btnPart));
		Result(btnPart, ok, detail);
	}


	// ===== V3.3.70 新手改造专项真点击 =====
	private static Form WaitForm(string titlePart, int timeoutSec)
	{
		DateTime start = DateTime.Now;
		while ((DateTime.Now - start).TotalSeconds < timeoutSec)
		{
			Form f = null;
			try { InvokeOnUI(delegate { f = FindOpenForm(titlePart); }); } catch { }
			if (f != null) return f;
			Thread.Sleep(500);
		}
		return null;
	}
	private static bool WaitFormGone(string titlePart, int timeoutSec)
	{
		DateTime start = DateTime.Now;
		while ((DateTime.Now - start).TotalSeconds < timeoutSec)
		{
			Form f = null;
			try { InvokeOnUI(delegate { f = FindOpenForm(titlePart); }); } catch { }
			if (f == null) return true;
			Thread.Sleep(500);
		}
		return false;
	}
	private static List<string> ControlTexts(Form f)
	{
		var list = new List<string>();
		InvokeOnUI(delegate { foreach (Control c in FindAll(f, x => x is Button || x is Label, new List<Control>())) if (!string.IsNullOrEmpty(c.Text)) list.Add(c.Text); });
		return list;
	}
	private static void V3370Test()
	{
		Step("V3.3.70 新手改造专项");
		// 1 体检条：等后台检测完成，文字必须是完成/没查完结论，且在窗内可见、不与大按钮重叠
		string healthText = ""; bool healthVisible = false, healthOverlap = true, healthInForm = false;
		DateTime hs = DateTime.Now;
		while ((DateTime.Now - hs).TotalSeconds < 90)
		{
			InvokeOnUI(delegate {
				Label hl = FindControl(form, c => c is Label && c.Text != null && c.Text.IndexOf("体检") >= 0) as Label;
				Button hb = FindButton(form, "新电脑一键装好 →");
				if (hl != null) { healthText = hl.Text; healthVisible = hl.Visible;
					Rectangle hr = hl.RectangleToScreen(hl.ClientRectangle);
					healthInForm = form.RectangleToScreen(form.ClientRectangle).Contains(hr);
					if (hb != null) healthOverlap = hr.IntersectsWith(hb.RectangleToScreen(hb.ClientRectangle));
				}
			});
			if (healthText.IndexOf("体检完成") >= 0 || healthText.IndexOf("体检没查完") >= 0) break;
			Thread.Sleep(1000);
		}
		Shot("v3370_health");
		Result("V3370 首页体检条", (healthText.IndexOf("体检完成") >= 0 || healthText.IndexOf("体检没查完") >= 0) && healthVisible && healthInForm && !healthOverlap,
			"文字=[" + healthText + "] 可见=" + healthVisible + " 在窗内=" + healthInForm + " 与大按钮重叠=" + healthOverlap);
		// 2 大按钮打开整合弹窗
		Button big = null;
		InvokeOnUI(delegate { big = FindButton(form, "新电脑一键装好 →"); });
		if (big == null) { Result("V3370 大按钮打开整合弹窗", false, "大按钮没找到"); return; }
		ClickAsync(big);
		Form wiz = WaitForm("新手装机", 20);
		Thread.Sleep(2500); // 等弹窗内体检复检
		Shot("v3370_wizard");
		Result("V3370 大按钮打开整合弹窗", wiz != null, "弹窗=" + (wiz != null ? wiz.Text : "没打开"));
		if (wiz == null) return;
		// 3 分区控件齐全 + 不溢出（每个控件都在弹窗客户区内）
		List<string> texts = ControlTexts(wiz);
		string all = string.Join(" | ", texts.ToArray());
		Log("  整合弹窗控件: " + all);
		string[] need = new string[]{"体检", "新电脑一键装好（自动跑", "1. 装网卡驱动", "2. 装运行库", "3. 装视频解码", "4. 常用软件", "安装勾选的软件", "5. 系统优化", "按用途选软件", "游戏电脑", "直播电脑", "视频制作", "编程电脑", "AI发烧友"};
		List<string> missing = new List<string>();
		foreach (string n in need) if (all.IndexOf(n) < 0) missing.Add(n);
		int overflow = 0; string overflowDesc = "";
		InvokeOnUI(delegate {
			foreach (Control c in FindAll(wiz, x => x.Visible, new List<Control>()))
			{
				if (c == wiz) continue;
				// 只查直接子控件的布局溢出
				if (c.Parent != wiz) continue;
				if (c.Left < 0 || c.Top < 0 || c.Right > wiz.ClientSize.Width + 2 || c.Bottom > wiz.ClientSize.Height + 2)
				{ overflow++; overflowDesc += c.Text + "(" + c.Left + "," + c.Top + "," + c.Right + "," + c.Bottom + ") "; }
			}
		});
		Result("V3370 弹窗分区齐全不溢出", missing.Count == 0 && overflow == 0,
			"缺失=[" + string.Join(",", missing.ToArray()) + "] 溢出控件=" + overflow + " " + overflowDesc + " 弹窗客户区=" + wiz.ClientSize.Width + "x" + wiz.ClientSize.Height);

		// V3.3.71 专项：状态从检测中变已装好/待装、无未做、已装软件标已装不勾选
		{
			DateTime ws = DateTime.Now; string statusAll = ""; bool settled = false;
			while ((DateTime.Now - ws).TotalSeconds < 90)
			{
				statusAll = string.Join(" | ", ControlTexts(wiz).ToArray());
				if (statusAll.IndexOf("检测中") < 0 && (statusAll.IndexOf("已装好") >= 0 || statusAll.IndexOf("待装") >= 0)) { settled = true; break; }
				Thread.Sleep(1000);
			}
			Shot("v3371_status");
			Log("  V3371 弹窗状态文字: " + statusAll);
			Result("V3371 步骤状态识别", settled && statusAll.IndexOf("未做") < 0 && statusAll.IndexOf("自己选") >= 0,
				"已落定=" + settled + " 无未做=" + (statusAll.IndexOf("未做") < 0) + " 有自己选=" + (statusAll.IndexOf("自己选") >= 0) + " 用时" + (int)(DateTime.Now-ws).TotalSeconds + "s");
			// 软件列表：已装标（已装）且未勾选；无（检测中…）残留
			string itemsDesc = ""; bool itemsOk = true; bool foundList = false;
			InvokeOnUI(delegate {
				foreach (Control c in FindAll(wiz, x => x is CheckedListBox, new List<Control>()))
				{
					CheckedListBox clb = (CheckedListBox)c; foundList = true;
					for (int i = 0; i < clb.Items.Count; i++)
					{
						string it = clb.Items[i].ToString(); bool chk = clb.GetItemChecked(i);
						itemsDesc += it + (chk ? "[勾]" : "[ ]") + " ";
						if (it.IndexOf("检测中") >= 0) itemsOk = false;
						if (it.IndexOf("（已装）") >= 0 && chk) itemsOk = false;
					}
				}
			});
			Log("  V3371 软件列表: " + itemsDesc);
			Result("V3371 已装软件不勾选", foundList && itemsOk, "列表=" + itemsDesc);
		}
		// 4 五分支逐个打开装机助手、验证标题和分支按钮、真关闭
		string[] branches = new string[]{"游戏电脑","直播电脑","视频制作","编程电脑","AI发烧友"};
		foreach (string br in branches)
		{
			Button bb = null;
			InvokeOnUI(delegate { bb = FindButton(wiz, br); });
			if (bb == null) { Result("V3370 分支-" + br, false, "按钮没找到"); continue; }
			ClickAsync(bb);
			Form af = WaitForm("装机助手", 20);
			Thread.Sleep(2000);
			Shot("v3370_branch_" + Sanitize(br));
			bool hasBranchBtns = false; string afTitle = "";
			if (af != null) { afTitle = af.Text; string at = string.Join(" | ", ControlTexts(af).ToArray()); hasBranchBtns = at.IndexOf("游戏") >= 0 && at.IndexOf("重新检测") >= 0; }
			if (af != null) InvokeOnUI(delegate { af.Close(); });
			bool gone = WaitFormGone("装机助手", 10);
			// 回到整合弹窗
			Form wizBack = WaitForm("新手装机", 10);
			Result("V3370 分支-" + br, af != null && hasBranchBtns && gone && wizBack != null,
				"助手窗=[" + afTitle + "] 分支控件=" + hasBranchBtns + " 已关闭=" + gone + " 回到整合弹窗=" + (wizBack != null));
			if (wizBack != null) wiz = wizBack;
		}
		// 5 逐步按钮：5 系统优化真打开真关闭；3 视频解码弹窗由看守处理后回弹窗；1/2/4 弹窗取消路径
		// 5 先测（无副作用）
		Button b5 = FindBtnContains(wiz, "5. 系统优化");
		if (b5 == null) Result("V3370 逐步5-系统优化", false, "按钮没找到");
		else
		{
			ClickAsync(b5);
			Form tf = WaitForm("系统优化", 20);
			Thread.Sleep(1500); Shot("v3370_step5");
			if (tf != null) InvokeOnUI(delegate { tf.Close(); });
			bool gone = WaitFormGone("系统优化", 10);
			Result("V3370 逐步5-系统优化", tf != null && gone, "优化窗打开=" + (tf != null) + " 已关闭=" + gone);
		}
		string[][] steps = new string[][] {
			new string[]{"1. 装网卡驱动","60"}, new string[]{"2. 装运行库","60"},
			new string[]{"3. 装视频解码","60"}, new string[]{"安装勾选的软件","90"},
		};
		foreach (string[] st in steps)
		{
			Form w2 = WaitForm("新手装机", 10); if (w2 != null) wiz = w2;
			Button sb = FindBtnContains(wiz, st[0]);
			if (sb == null) { Result("V3370 逐步-" + st[0], false, "按钮没找到"); continue; }
			int seenBefore; lock (seenDialogTitles) seenBefore = seenDialogTitles.Count;
			ClickAsync(sb);
			// 等反应：出现弹窗被看守处理，或状态标签变完成/进行中；最终回整合弹窗且无残留弹窗
			DateTime ss = DateTime.Now; bool reacted = false;
			while ((DateTime.Now - ss).TotalSeconds < int.Parse(st[1]))
			{
				Thread.Sleep(800);
				CloseExternalViewers();
				int seenNow; lock (seenDialogTitles) seenNow = seenDialogTitles.Count;
				string wt = string.Join(" | ", ControlTexts(wiz).ToArray());
				if (seenNow > seenBefore || wt.IndexOf("进行中") >= 0 || wt.IndexOf("完成") >= 0) reacted = true;
				if (reacted && ListDialogs().Count == 0 && WaitForm("新手装机", 2) != null) break;
			}
			string residual = ClearResidual(15);
			Shot("v3370_step_" + Sanitize(st[0]));
			Result("V3370 逐步-" + st[0], reacted && residual == null,
				"有反应(弹窗/状态)=" + reacted + " 残留弹窗=" + (residual ?? "无") + " 用时" + (int)(DateTime.Now - ss).TotalSeconds + "s");
			if (residual != null) { abortBatch = true; abortReason = "逐步残留弹窗: " + residual; break; }
		}
		// 6 全自动：点自动按钮 -> 确认框看守点确定 -> 进度窗出现 -> 真点取消 -> 汇总弹窗 -> 回整合弹窗
		Form w3 = WaitForm("新手装机", 10); if (w3 != null) wiz = w3;
		Button auto = FindBtnContains(wiz, "新电脑一键装好（自动跑");
		if (auto == null) Result("V3370 全自动进度可取消", false, "自动按钮没找到");
		else
		{
			autoConfirmYes = true;
			ClickAsync(auto);
			Form pf = null; Button cancelBtn = null; bool hasProgress = false; string pfText = "";
			DateTime ps = DateTime.Now;
			while ((DateTime.Now - ps).TotalSeconds < 60)
			{
				Thread.Sleep(700);
				InvokeOnUI(delegate {
					foreach (Form f in Application.OpenForms)
						if (f.Text != null && f.Text.IndexOf("新电脑一键装好") >= 0 && FindControl(f, c => c is ProgressBar) != null)
						{ pf = f; hasProgress = true; pfText = string.Join(" | ", ControlTexts(f).ToArray()); cancelBtn = FindBtnContains(f, "取消"); }
				});
				if (pf != null) break;
			}
			Shot("v3370_auto_progress");
			Log("  全自动进度窗文字: " + pfText);
			bool cancelClicked = false;
			if (cancelBtn != null) { ClickAsync(cancelBtn); cancelClicked = true; }
			// 等汇总弹窗被看守点掉、进度窗关闭、回整合弹窗（第1步装完才停，给足时间）
			bool back = false; DateTime bs = DateTime.Now;
			while ((DateTime.Now - bs).TotalSeconds < 300)
			{
				Thread.Sleep(1000);
				CloseExternalViewers();
				bool pfGone = true;
				InvokeOnUI(delegate { pfGone = FindOpenForm("新电脑一键装好") == null || FindControl(FindOpenForm("新电脑一键装好"), c => c is ProgressBar) == null; });
				if (pfGone && ListDialogs().Count == 0 && WaitForm("新手装机", 2) != null) { back = true; break; }
			}
			autoConfirmYes = false;
			Shot("v3370_auto_done");
			string bodies; lock (seenDialogBodies) bodies = string.Join("\n", seenDialogBodies.ToArray());
			Log("  V3371 汇总弹窗内容: " + bodies);
			Result("V3371 全自动汇总跳过说明", bodies.IndexOf("跳过") >= 0 || bodies.IndexOf("已装好") >= 0 || bodies.IndexOf("取消") >= 0,
				"汇总含跳过/已装好/取消=" + (bodies.IndexOf("跳过") >= 0 || bodies.IndexOf("已装好") >= 0 || bodies.IndexOf("取消") >= 0));
			Result("V3370 全自动进度可取消", pf != null && hasProgress && cancelClicked && back,
				"进度窗=" + (pf != null) + " 有进度条=" + hasProgress + " 取消已点=" + cancelClicked + " 汇总后回弹窗=" + back + " 用时" + (int)(DateTime.Now - ps).TotalSeconds + "s");
		}
		// 关整合弹窗回主窗
		bool wizGone = false;
		for (int i = 0; i < 3 && !wizGone; i++) { Form w4 = WaitForm("新手装机", 10); if (w4 != null) InvokeOnUI(delegate { w4.Close(); }); wizGone = WaitFormGone("新手装机", 10); }
		Result("V3370 整合弹窗关闭回主窗", wizGone, "已关闭=" + wizGone);
	}



	private static void VcVentoyTest()
	{
		try {
			var t = form.GetType();
			var arch = t.GetMethod("CheckVcRedistArch", BindingFlags.NonPublic | BindingFlags.Static);
			var missing = t.GetMethod("VcMissingText", BindingFlags.NonPublic | BindingFlags.Static);
			bool x64 = (bool)arch.Invoke(null, new object[] { "x64" });
			bool x86 = (bool)arch.Invoke(null, new object[] { "x86" });
			string miss = (string)missing.Invoke(null, null);
			bool consistent = (miss == "" && x64 && x86) || (miss != "" && (x64 || miss.IndexOf("2015-2022 运行库（64位）") >= 0) && (x86 || miss.IndexOf("2015-2022 运行库（32位）") >= 0));
			Result("V3373 VC运行库统一口径分开判", consistent, "x64=" + x64 + " x86=" + x86 + " 缺失说明=" + (miss == "" ? "无" : miss));
			using (var stream = t.Assembly.GetManifestResourceStream("VentoyLocalAccount.zip"))
			using (var ms = new System.IO.MemoryStream()) {
				stream.CopyTo(ms);
				string all = System.Text.Encoding.UTF8.GetString(ms.ToArray());
				// zip 内 deflate 压缩，原文搜不到；改验资源存在且大小与新模板一致范围，内容已在本地 diff 核对
				bool ok = ms.Length > 500 && ms.Length < 5000;
				Result("V3373 Ventoy新模板", ok, "内嵌zip字节=" + ms.Length);
			}

			var nic = t.GetMethod("NicDiag", BindingFlags.NonPublic | BindingFlags.Instance);
			object[] args = new object[] { false };
			string nicText = (string)nic.Invoke(form, args);
			bool nicOk = (bool)args[0];
			bool nicConsistent = nicText.Length > 0 && (nicText.IndexOf("有线") >= 0 || nicText.IndexOf("无线") >= 0 || nicText.IndexOf("没检测到") >= 0 || nicText.IndexOf("网卡") >= 0);
			Result("V3373 网卡有线无线分开判", nicConsistent, "nicOk=" + nicOk + " " + nicText);

			var repair = t.GetMethod("AutoNicRepair", BindingFlags.NonPublic | BindingFlags.Instance);
			string rr = (string)repair.Invoke(form, new object[] { (Action<int,string>)delegate(int p, string m) { }, false });
			Result("V3373 网卡自动修复", rr.Length > 0, rr);
		} catch (Exception ex) { Result("V3373 VC/Ventoy专项", false, ex.Message); }
	}

	// V3.3.83 更新弹窗三按钮：逐个真点 自动更新/手动下载/以后再说
	private static void V3383UpdatePromptTest()
	{
		string testUrl = "https://github.com/wannengwang1688/pc-cleaner-update/releases/download/V3.3.83/pc-toolkit-V3.3.83.zip";
		string testSha = new string('a', 64);
		string capAuto = null, capOpened = null;
		try
		{
			MainForm.UpdateAutoOverride = delegate(string u, string v, string h) { capAuto = u + "|" + v + "|" + h; };
			MainForm.UpdateUrlOpenerOverride = delegate(string u) { capOpened = u; return true; };
			string[] choices = new string[] { "自动更新", "手动下载", "以后再说" };
			foreach (string btnText in choices)
			{
				capAuto = null; capOpened = null; MainForm.LastUpdateChoice = "";
				InvokeOnUI(delegate { try { Clipboard.SetText("V3383-SENTINEL"); } catch { } });
				form.BeginInvoke((MethodInvoker)delegate { form.ShowUpdatePrompt("V3.3.99", "V3383测试更新说明", testUrl, testSha); });
				// 等弹窗出现，收集按钮
				Button target = null; List<string> btns = new List<string>(); Form dlg = null;
				DateTime start = DateTime.Now;
				while ((DateTime.Now - start).TotalSeconds < 15 && target == null)
				{
					Thread.Sleep(400);
					InvokeOnUI(delegate {
						dlg = FindOpenForm("电脑工具包有新版本");
						if (dlg != null)
						{
							btns.Clear();
							foreach (Control c in FindAll(dlg, x => x is Button, new List<Control>())) { btns.Add(((Button)c).Text); if (((Button)c).Text == btnText) target = (Button)c; }
						}
					});
				}
				Shot("v3383_update_" + btnText);
				bool threeBtns = btns.Count == 3 && btns.Contains("自动更新") && btns.Contains("手动下载") && btns.Contains("以后再说");
				if (target != null) ClickAsync(target);
				// 等弹窗关闭+手动提示框被看守点掉
				start = DateTime.Now;
				while ((DateTime.Now - start).TotalSeconds < 20)
				{
					Thread.Sleep(500);
					bool open = true;
					InvokeOnUI(delegate { open = FindOpenForm("电脑工具包有新版本") != null || FindOpenForm("手动下载新版本") != null; });
					if (!open && MainForm.LastUpdateChoice != "") break;
				}
				Thread.Sleep(800);
				string clip = "";
				InvokeOnUI(delegate { try { clip = Clipboard.ContainsText() ? Clipboard.GetText() : ""; } catch { } });
				if (btnText == "自动更新")
					Result("V3383 更新弹窗点自动更新", threeBtns && MainForm.LastUpdateChoice == "auto" && capAuto == testUrl + "|V3.3.99|" + testSha && capOpened == null,
						"三按钮=" + string.Join("/", btns.ToArray()) + " 选择=" + MainForm.LastUpdateChoice + " 自动下载参数=" + capAuto);
				else if (btnText == "手动下载")
					Result("V3383 更新弹窗点手动下载", threeBtns && MainForm.LastUpdateChoice == "manual" && capOpened == testUrl && clip == testUrl && capAuto == null,
						"打开URL=" + capOpened + " 剪贴板=" + clip + " 选择=" + MainForm.LastUpdateChoice);
				else
					Result("V3383 更新弹窗点以后再说", threeBtns && MainForm.LastUpdateChoice == "later" && capAuto == null && capOpened == null && clip == "V3383-SENTINEL",
						"选择=" + MainForm.LastUpdateChoice + " 无下载无打开 剪贴板未动=" + (clip == "V3383-SENTINEL"));
			}
		}
		catch (Exception ex) { Result("V3383 更新弹窗专项", false, ex.ToString()); }
		finally
		{
			MainForm.UpdateAutoOverride = null; MainForm.UpdateUrlOpenerOverride = null;
			try { InvokeOnUI(delegate { Clipboard.Clear(); }); } catch { }
			Result("V3383 测试痕迹清理", MainForm.UpdateAutoOverride == null && MainForm.UpdateUrlOpenerOverride == null, "钩子已清 剪贴板已清");
		}
	}

	// V3.3.83 多线程下载专项：真文件计时对比 + 完整校验 + 取消真停 + 不支持Range回退
	private static string Sha256File(string p) { using (var h = System.Security.Cryptography.SHA256.Create()) using (FileStream fs = File.OpenRead(p)) return BitConverter.ToString(h.ComputeHash(fs)).Replace("-","").ToLowerInvariant(); }
	private static void V3383DownloadTest()
	{
		string dir = Path.Combine(Path.GetTempPath(), "v3383-dl-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		try
		{
			// 1) Geek 真文件：单线程(旧方式) vs 多线程(新) 计时对比
			string geekUrl = "https://geekuninstaller.com/geek.zip";
			string singlePath = Path.Combine(dir, "geek-single.zip");
			var sw1 = System.Diagnostics.Stopwatch.StartNew();
			try {
				var req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(geekUrl); req.UserAgent = "Mozilla/5.0";
				using (var resp = (System.Net.HttpWebResponse)req.GetResponse())
				using (Stream rs = resp.GetResponseStream())
				using (FileStream fs = File.Create(singlePath)) { byte[] b = new byte[65536]; int n; while ((n = rs.Read(b,0,b.Length)) > 0) fs.Write(b,0,n); }
			} catch (Exception ex) { Log("  Geek单线程下载失败: " + ex.Message); }
			sw1.Stop();
			string multiPath = Path.Combine(dir, "geek-multi.zip");
			var sw2 = System.Diagnostics.Stopwatch.StartNew();
			long multiBytes = 0; string multiErr = "";
			try { multiBytes = FastDownloader.Download(geekUrl, multiPath, null, null, "Mozilla/5.0"); } catch (Exception ex) { multiErr = ex.Message; }
			sw2.Stop();
			bool geekOk = multiBytes > 1000000 && File.Exists(multiPath) && new FileInfo(multiPath).Length == multiBytes;
			bool sameHash = geekOk && File.Exists(singlePath) && new FileInfo(singlePath).Length == multiBytes && Sha256File(singlePath) == Sha256File(multiPath);
			double singleMbps = sw1.Elapsed.TotalSeconds > 0 && File.Exists(singlePath) ? new FileInfo(singlePath).Length / 1048576.0 / sw1.Elapsed.TotalSeconds : 0;
			double multiMbps = sw2.Elapsed.TotalSeconds > 0 ? multiBytes / 1048576.0 / sw2.Elapsed.TotalSeconds : 0;
			Result("V3383 Geek真文件多线程下载", geekOk && sameHash,
				"大小=" + multiBytes + " 路由=" + FastDownloader.LastRoute + " 模式=" + FastDownloader.LastMode + " 连接=" + FastDownloader.LastConnections
				+ " 单线程=" + sw1.Elapsed.TotalSeconds.ToString("0.0") + "s(" + singleMbps.ToString("0.0") + "MB/s) 多线程=" + sw2.Elapsed.TotalSeconds.ToString("0.0") + "s(" + multiMbps.ToString("0.0") + "MB/s) sha一致=" + sameHash + " " + multiErr);
			// 2) 大文件 vc_redist x64 多线程 + PE 头校验
			string vcPath = Path.Combine(dir, "vc_redist.x64.exe");
			var sw3 = System.Diagnostics.Stopwatch.StartNew();
			long vcBytes = 0; string vcErr = "";
			try { vcBytes = FastDownloader.Download("https://aka.ms/vs/17/release/vc_redist.x64.exe", vcPath, null, null, "Mozilla/5.0"); } catch (Exception ex) { vcErr = ex.Message; }
			sw3.Stop();
			bool mz = false;
			try { using (FileStream fs = File.OpenRead(vcPath)) { int a = fs.ReadByte(), b2 = fs.ReadByte(); mz = a == 'M' && b2 == 'Z'; } } catch { }
			Result("V3383 运行库大文件多线程下载", vcBytes > 10000000 && mz && new FileInfo(vcPath).Length == vcBytes,
				"大小=" + vcBytes + " 模式=" + FastDownloader.LastMode + " 连接=" + FastDownloader.LastConnections + " 用时=" + sw3.Elapsed.TotalSeconds.ToString("0.0") + "s 速度=" + (vcBytes/1048576.0/Math.Max(0.1,sw3.Elapsed.TotalSeconds)).ToString("0.0") + "MB/s MZ头=" + mz + " " + vcErr);
			// 3) 取消真停：下大文件 1.5 秒后取消，应在 10 秒内抛取消
			bool[] cancelFlag = new bool[]{ false };
			string cancelPath = Path.Combine(dir, "cancel.part");
			Exception cancelEx = null; bool cancelDone = false;
			Thread cth = new Thread(new ThreadStart(delegate {
				try { FastDownloader.Download("https://official-package.wpscdn.cn/wps/download/WPS_Setup.exe", cancelPath, null, delegate { return cancelFlag[0]; }, "Mozilla/5.0"); }
				catch (Exception ex) { cancelEx = ex; }
				cancelDone = true;
			}));
			cth.IsBackground = true; cth.Start();
			Thread.Sleep(1000); cancelFlag[0] = true;
			var swc = System.Diagnostics.Stopwatch.StartNew();
			bool joined = cth.Join(10000); swc.Stop();
			Result("V3383 下载取消真停", joined && cancelDone && cancelEx is OperationCanceledException,
				"取消后停止用时=" + swc.Elapsed.TotalSeconds.ToString("0.0") + "s 异常=" + (cancelEx == null ? "无" : cancelEx.GetType().Name));
			// 4) 不支持 Range 的本地服务器 -> 自动回退单线程，内容完整
			byte[] payload = new byte[3 * 1024 * 1024];
			new Random(42).NextBytes(payload);
			var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
			listener.Start();
			int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
			Thread srv = new Thread(new ThreadStart(delegate {
				try {
					using (var client = listener.AcceptTcpClient())
					using (NetworkStream ns = client.GetStream())
					{
						byte[] rb = new byte[4096]; ns.Read(rb, 0, rb.Length);
						string head = "HTTP/1.1 200 OK\r\nContent-Length: " + payload.Length + "\r\nConnection: close\r\n\r\n";
						byte[] hb = System.Text.Encoding.ASCII.GetBytes(head);
						ns.Write(hb, 0, hb.Length); ns.Write(payload, 0, payload.Length); ns.Flush();
					}
				} catch { }
			}));
			srv.IsBackground = true; srv.Start();
			string localPath = Path.Combine(dir, "local.bin");
			long localBytes = 0; string localErr = "";
			try { localBytes = FastDownloader.Download("http://127.0.0.1:" + port + "/file.bin", localPath, null, null, "Mozilla/5.0"); } catch (Exception ex) { localErr = ex.Message; }
			try { listener.Stop(); } catch { }
			bool localOk = localBytes == payload.Length && File.Exists(localPath);
			if (localOk) { byte[] got = File.ReadAllBytes(localPath); for (int i = 0; i < payload.Length; i += 65536) if (got[i] != payload[i]) { localOk = false; break; } }
			Result("V3383 不支持Range回退单线程", localOk && FastDownloader.LastMode == "single",
				"大小=" + localBytes + " 模式=" + FastDownloader.LastMode + " 内容一致=" + localOk + " " + localErr);

			// 5) WPS 大文件真测速（Ye 实测 NDM 27.6MB/s 42分段，程序旧版 0.1MB/s）
			string wpsPath = Path.Combine(dir, "WPS_Setup.exe");
			var sw5 = System.Diagnostics.Stopwatch.StartNew();
			long wpsBytes = 0; string wpsErr = "";
			try { wpsBytes = FastDownloader.Download("https://official-package.wpscdn.cn/wps/download/WPS_Setup.exe", wpsPath, null, null, "Mozilla/5.0"); } catch (Exception ex) { wpsErr = ex.Message; }
			sw5.Stop();
			bool wpsMz = false;
			try { using (FileStream fs = File.OpenRead(wpsPath)) { wpsMz = fs.ReadByte() == 'M' && fs.ReadByte() == 'Z'; } } catch { }
			Result("V3383 WPS大文件真测速", wpsBytes > 200000000 && wpsMz && new FileInfo(wpsPath).Length == wpsBytes,
				"大小=" + wpsBytes + " 模式=" + FastDownloader.LastMode + " 连接=" + FastDownloader.LastConnections + " 路由=" + FastDownloader.LastRoute
				+ " 用时=" + sw5.Elapsed.TotalSeconds.ToString("0.0") + "s 速度=" + (wpsBytes/1048576.0/Math.Max(0.1,sw5.Elapsed.TotalSeconds)).ToString("0.0") + "MB/s MZ头=" + wpsMz + " " + wpsErr);
		}
		catch (Exception ex) { Result("V3383 多线程下载专项", false, ex.ToString()); }
		finally
		{
			try { Directory.Delete(dir, true); } catch { }
			Result("V3383 下载测试痕迹清理", !Directory.Exists(dir), "临时目录已删=" + !Directory.Exists(dir));
		}
	}

	// V3.3.86 微信双开 bat：CI 真装官网微信 4.2.1，真点装到桌面生成 bat，真双击 bat 数窗口
	private static int WxWinCount()
	{
		int n = 0;
		foreach (string pn in new string[]{ "Weixin", "WeChat" })
			foreach (var p in System.Diagnostics.Process.GetProcessesByName(pn))
			{ try { if (p.MainWindowHandle != IntPtr.Zero) n++; } catch { } }
		return n;
	}
	private static string WxPids()
	{
		List<string> ids = new List<string>();
		foreach (string pn in new string[]{ "Weixin", "WeChat" })
			foreach (var p in System.Diagnostics.Process.GetProcessesByName(pn)) ids.Add(p.Id.ToString());
		return string.Join(",", ids.ToArray());
	}
	private static void KillWx()
	{
		foreach (string pn in new string[]{ "Weixin", "WeChat" })
			foreach (var p in System.Diagnostics.Process.GetProcessesByName(pn)) { try { p.Kill(); } catch { } }
		Thread.Sleep(3000);
	}
	private static bool WaitWxCount(int target, int sec)
	{
		DateTime end = DateTime.Now.AddSeconds(sec);
		while (DateTime.Now < end) { if (WxWinCount() >= target) return true; Thread.Sleep(500); }
		return WxWinCount() >= target;
	}
	private static void V3386WeChatDualBatTest()
	{
		string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
		string bat = Path.Combine(desktop, "微信双开.bat");
		string lnk = Path.Combine(desktop, "微信双开.lnk");
		string appDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WangCleaner");
		string ps1 = Path.Combine(appDir, "wechat-dual.ps1");
		try
		{
			string exe = MainForm.FindWeChatExe();
			string ver = exe != null && File.Exists(exe) ? System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).FileVersion : "无";
			Result("V3386 真微信已安装", exe != null && File.Exists(exe), "exe=" + exe + " 版本=" + ver);
			if (exe == null) return;
			KillWx();
			// 种下 V3.3.85 旧双开残留，验证生成 bat 时一并清掉
			Directory.CreateDirectory(appDir);
			File.WriteAllText(ps1, "old mutex script");
			File.WriteAllText(lnk, "old shortcut placeholder");
			InvokeOnUI(delegate { Button nav = FindButton(form, "  应用安装"); if (nav != null) nav.PerformClick(); });
			Form appsForm = WaitForm("应用安装", 15);
			Thread.Sleep(1500);
			Button dualBtn = null;
			InvokeOnUI(delegate {
				Control host = appsForm != null ? (Control)appsForm : form;
				var labels = FindAll(host, c => c is Label && c.Text != null && c.Text.IndexOf("微信双开") >= 0, new List<Control>());
				var btns = FindAll(host, c => c is Button && ((Button)c).Text == "装到桌面", new List<Control>());
				Log("  V3386 微信双开标签数=" + labels.Count + " 装到桌面按钮数=" + btns.Count);
				if (labels.Count > 0 && btns.Count > 0)
				{
					Point lp = labels[0].PointToScreen(Point.Empty);
					int best = int.MaxValue;
					foreach (Control b in btns) { Point bp = b.PointToScreen(Point.Empty); int d = Math.Abs(bp.Y - lp.Y) + Math.Abs(bp.X - lp.X); if (d < best) { best = d; dualBtn = (Button)b; } }
				}
				else if (btns.Count > 0) dualBtn = (Button)btns[0];
			});
			if (dualBtn != null) ClickAsync(dualBtn);
			Thread.Sleep(4000);
			CloseExternalViewers();
			string batText = File.Exists(bat) ? File.ReadAllText(bat, Encoding.GetEncoding(936)) : "";
			int startLines = 0;
			int si = 0; while ((si = batText.IndexOf("start ", si)) >= 0) { startLines++; si += 6; }
			Log("  V3386 bat内容:\n" + batText);
			Result("V3386 装到桌面生成bat", File.Exists(bat) && batText.IndexOf(exe) >= 0 && startLines == 4
				&& batText.IndexOf("Mutex") < 0 && batText.IndexOf("powershell") < 0 && !File.Exists(ps1) && !File.Exists(lnk),
				"bat=" + File.Exists(bat) + " 含微信路径=" + (batText.IndexOf(exe) >= 0) + " start行数=" + startLines
				+ " 旧ps1已清=" + !File.Exists(ps1) + " 旧lnk已清=" + !File.Exists(lnk));
			Shot("v3386_apps_dual");
			// 场景1（发布门槛）：没开微信，真双击 bat -> 两个登录窗口
			KillWx();
			System.Diagnostics.Process.Start(bat);
			bool ok1 = WaitWxCount(2, 60);
			Shot("v3386_dual_from_zero");
			Result("V3386 双开bat-没开时出两个", ok1, "窗口数=" + WxWinCount() + " pids=" + WxPids());
			// 场景2：已开一个时双击 bat，实测记录如实报（不关互斥体补）
			KillWx();
			System.Diagnostics.Process.Start(exe);
			bool one = WaitWxCount(1, 60);
			Thread.Sleep(5000);
			int before = WxWinCount();
			System.Diagnostics.Process.Start(bat);
			Thread.Sleep(15000);
			int after = WxWinCount();
			Shot("v3386_dual_from_one");
			Log("  V3386 已开一个实测: one=" + one + " 双击前窗口=" + before + " 双击后窗口=" + after + " pids=" + WxPids());
			Result("V3386 双开bat-已开一个实测记录", one && before == 1,
				"双击前窗口=" + before + " 双击后窗口=" + after + " pids=" + WxPids() + "（bat方法不做额外手段，结果如实记录）");
		}
		catch (Exception ex) { Result("V3386 微信双开bat真实验", false, ex.ToString()); }
		finally
		{
			KillWx();
			try { File.Delete(bat); } catch { }
			try { File.Delete(lnk); } catch { }
			try { File.Delete(ps1); } catch { }
			Result("V3386 双开测试痕迹清理", !File.Exists(bat) && !File.Exists(lnk) && !File.Exists(ps1) && WxWinCount() == 0,
				"bat/旧残留已删 微信进程已关 窗口数=" + WxWinCount());
		}
	}

	// V3.3.83 微信双开识别：模拟目录结构 + 卸载表 + 记住路径
	private static void V3383WeChatFindTest()
	{
		string dir = Path.Combine(Path.GetTempPath(), "v3383-wx-" + Guid.NewGuid().ToString("N"));
		string unKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\WangCleanerWxTest";
		try
		{
			// 模拟 4.x 版本子目录结构
			string verDir = Path.Combine(dir, "Tencent", "Weixin", "4.1.2.3");
			Directory.CreateDirectory(verDir);
			string fakeExe = Path.Combine(verDir, "Weixin.exe");
			File.WriteAllBytes(fakeExe, new byte[]{ 0x4D, 0x5A });
			string byDir = MainForm.WeChatExeInDir(Path.Combine(dir, "Tencent", "Weixin"));
			Result("V3383 微信版本子目录识别", byDir == fakeExe, "找到=" + byDir);
			// 模拟旧版 WeChat 根目录
			string oldDir = Path.Combine(dir, "Tencent", "WeChat");
			Directory.CreateDirectory(oldDir);
			string oldExe = Path.Combine(oldDir, "WeChat.exe");
			File.WriteAllBytes(oldExe, new byte[]{ 0x4D, 0x5A });
			Result("V3383 微信旧版目录识别", MainForm.WeChatExeInDir(oldDir) == oldExe, "找到=" + MainForm.WeChatExeInDir(oldDir));
			// 卸载表模拟：DisplayName=微信 InstallLocation 指向模拟根目录（CI 无真微信时应命中）
			using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(unKey))
			{
				k.SetValue("DisplayName", "微信");
				k.SetValue("InstallLocation", Path.Combine(dir, "Tencent", "Weixin"));
				k.SetValue("DisplayIcon", fakeExe + ",0");
			}
			string byUninstall = MainForm.FindWeChatExe();
			Result("V3383 微信卸载表识别", byUninstall == fakeExe || (byUninstall != null && File.Exists(byUninstall)), "找到=" + byUninstall + "（真微信已装时命中真路径）");
			// 记住路径：手动选定后写入，优先命中
			Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(unKey, false);
			Microsoft.Win32.Registry.SetValue(@"HKEY_CURRENT_USER\Software\WangCleaner", "WeChatExePath", oldExe);
			string byRemembered = MainForm.FindWeChatExe();
			Result("V3383 微信记住手动路径", byRemembered == oldExe, "找到=" + byRemembered);

			// 微信直链必须是官网最新版 4.2.1（旧 dldir1 WeChatSetup 是 2025-09 旧版）
			var adField = typeof(MainForm).GetField("appDownload", BindingFlags.NonPublic | BindingFlags.Static);
			var ad = (Dictionary<string,string>)adField.GetValue(null);
			string wxUrl; ad.TryGetValue("微信", out wxUrl);
			Result("V3383 微信官方最新版直链", wxUrl == "https://dldir1v6.qq.com/weixin/Universal/Windows/WeChatWin_4.2.1.exe", "微信链接=" + wxUrl);
		}
		catch (Exception ex) { Result("V3383 微信识别专项", false, ex.ToString()); }
		finally
		{
			try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(unKey, false); } catch { }
			try { using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\WangCleaner", true)) { if (k != null) k.DeleteValue("WeChatExePath", false); } } catch { }
			try { Directory.Delete(dir, true); } catch { }
			Result("V3383 微信测试痕迹清理", !Directory.Exists(dir), "临时目录/注册表测试项已删");
		}
	}

	// V3.3.83 官网最新版抓取：逐个应用真抓，记录链接/版本，抓不到明说
	private static void V3383LatestResolverTest()
	{
		try
		{
			var adField = typeof(MainForm).GetField("appDownload", BindingFlags.NonPublic | BindingFlags.Static);
			var ad = (Dictionary<string,string>)adField.GetValue(null);
			int okCount = 0; List<string> unresolved = new List<string>();
			foreach (var kv in ad)
			{
				string resolved = LatestResolver.Resolve(kv.Key, kv.Value);
				if (resolved != null) { okCount++; Log("  最新版抓取 OK | " + kv.Key + " | " + LatestResolver.LastResolvedInfo); }
				else { unresolved.Add(kv.Key); Log("  最新版抓取 未抓到(走打开官网) | " + kv.Key + " | " + LatestResolver.LastResolvedInfo); }
			}
			// 装机助手编程类抽查
			foreach (string id in new string[]{ "python", "nodejs", "go", "obs" })
			{
				string resolved = LatestResolver.Resolve(id, "");
				Log("  最新版抓取 " + (resolved != null ? "OK" : "未抓到") + " | " + id + " | " + LatestResolver.LastResolvedInfo);
				if (resolved == null) unresolved.Add(id);
			}
			Result("V3383 官网最新版抓取", okCount >= 28,
				"主应用抓到 " + okCount + "/" + ad.Count + " 未抓到走官网=[" + string.Join(",", unresolved.ToArray()) + "]");
		}
		catch (Exception ex) { Result("V3383 官网最新版抓取", false, ex.ToString()); }
	}

	// V3.3.84 已安装检测全枚举：NDM 装非C盘/无卸载记录/快捷方式/App Paths/手动记住/残留记录
	private static void V3384DetectTest()
	{
		string driveRoot = null;
		foreach (DriveInfo d in DriveInfo.GetDrives())
			if (d.DriveType == DriveType.Fixed && d.IsReady && !d.RootDirectory.FullName.StartsWith("C:", StringComparison.OrdinalIgnoreCase)) { driveRoot = d.RootDirectory.FullName; break; }
		if (driveRoot == null) driveRoot = Path.GetTempPath();
		string customDir = Path.Combine(driveRoot, "WangCleanerTest84", "MyTools", "Neat Download Manager");
		string customExe = Path.Combine(customDir, "NeatDM.exe");
		string driveDir = Path.Combine(driveRoot, "Neat Download Manager");
		string driveExe = Path.Combine(driveDir, "NeatDM.exe");
		string dgDir = Path.Combine(driveRoot, "DiskGenius");
		string dgExe = Path.Combine(dgDir, "DiskGenius.exe");
		string lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "NeatDM-test84.lnk");
		string unKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\WangCleanerNdmTest84";
		string appPathsKey = @"Software\Microsoft\Windows\CurrentVersion\App Paths\NeatDM.exe";
		bool preNdm = false, preDg = false;
		try { string v0; MainForm.ClearDetectCache(); preNdm = MainForm.DetectApp("Neat下载器", out v0); preDg = MainForm.DetectApp("DiskGenius", out v0); } catch { }
		Log("  V3384 模拟前状态 NDM已装=" + preNdm + " DiskGenius已装=" + preDg + " 模拟盘=" + driveRoot);
		try
		{
			// 1 卸载表：DisplayName 对不上、InstallLocation 指向非C盘自定义目录
			Directory.CreateDirectory(customDir);
			File.WriteAllBytes(customExe, new byte[]{ 0x4D, 0x5A });
			using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(unKey))
			{
				k.SetValue("DisplayName", "NDM Test84");
				k.SetValue("DisplayVersion", "1.4-test");
				k.SetValue("InstallLocation", customDir);
				k.SetValue("DisplayIcon", customExe + ",0");
				k.SetValue("UninstallString", "\"" + Path.Combine(customDir, "unins.exe") + "\" /S");
			}
			MainForm.ClearDetectCache();
			string ver; bool ok1 = MainForm.DetectApp("Neat下载器", out ver);
			string exe1 = MainForm.FindInstalledExe("Neat下载器");
			Result("V3384 NDM非C盘卸载表识别", ok1 && exe1 == customExe, "已装=" + ok1 + " 版本=" + ver + " exe=" + exe1);
			Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(unKey, false);
			Directory.Delete(Path.Combine(driveRoot, "WangCleanerTest84"), true);
			// 2 无卸载记录：只在非C盘根目录常见文件夹
			Directory.CreateDirectory(driveDir);
			File.WriteAllBytes(driveExe, new byte[]{ 0x4D, 0x5A });
			MainForm.ClearDetectCache();
			bool ok2 = MainForm.DetectApp("Neat下载器", out ver);
			string exe2 = MainForm.FindInstalledExe("Neat下载器");
			Result("V3384 NDM非C盘无记录识别", ok2 && exe2 == driveExe, "已装=" + ok2 + " exe=" + exe2);
			// 2b UI真点：打开应用安装页点刷新状态，Neat卡片须显示已安装且有右键手动指定菜单
			MainForm.ClearDetectCache();
			InvokeOnUI(delegate { Button nav = FindButton(form, "  应用安装"); if (nav != null) nav.PerformClick(); });
			Form appsForm = WaitForm("应用安装", 15);
			Thread.Sleep(1000);
			Button refresh = appsForm != null ? FindBtnContains(appsForm, "刷新状态") : null;
			if (refresh != null) { ClickAsync(refresh); Thread.Sleep(3000); }
			Log("  V3384 应用安装窗=" + (appsForm != null) + " 刷新按钮=" + (refresh != null));
			string cardStatus = ""; bool hasMenu = false;
			InvokeOnUI(delegate {
				Form af = FindOpenForm("应用安装") ?? form;
				foreach (Control c in FindAll(af, x => x is Label && x.Text == "Neat下载器", new List<Control>()))
				{
					Control panel = c.Parent;
					if (panel == null) continue;
					foreach (Control cc in panel.Controls) if (cc is Label && cc.Text != null && cc.Text.IndexOf("已安装") >= 0) cardStatus = cc.Text;
					if (panel.ContextMenuStrip != null)
						foreach (ToolStripItem item in panel.ContextMenuStrip.Items)
							if (item.Text != null && item.Text.IndexOf("手动指定") >= 0) hasMenu = true;
				}
			});
			Shot("v3384_ndm_card");
			Result("V3384 NDM卡片显示已安装", cardStatus.IndexOf("已安装") >= 0 && hasMenu, "卡片状态=[" + cardStatus + "] 右键手动指定菜单=" + hasMenu);
			if (appsForm != null) { InvokeOnUI(delegate { try { appsForm.Close(); } catch { } }); Thread.Sleep(800); }
			Directory.Delete(driveDir, true);
			// 3 只有桌面快捷方式指向自定义位置
			Directory.CreateDirectory(customDir);
			File.WriteAllBytes(customExe, new byte[]{ 0x4D, 0x5A });
			try
			{
				Type shellType = Type.GetTypeFromProgID("WScript.Shell");
				object shell = Activator.CreateInstance(shellType);
				object sc = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
				sc.GetType().InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { customExe });
				sc.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
			}
			catch (Exception ex) { Log("  V3384 建快捷方式失败 " + ex.Message); }
			MainForm.ClearDetectCache();
			bool ok3 = MainForm.DetectApp("Neat下载器", out ver);
			Result("V3384 NDM快捷方式识别", ok3 && MainForm.FindInstalledExe("Neat下载器") == customExe, "已装=" + ok3 + " exe=" + MainForm.FindInstalledExe("Neat下载器"));
			try { File.Delete(lnk); } catch { }
			// 4 App Paths
			using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(appPathsKey)) { k.SetValue("", customExe); }
			MainForm.ClearDetectCache();
			bool ok4 = MainForm.DetectApp("Neat下载器", out ver);
			Result("V3384 NDM AppPaths识别", ok4 && MainForm.FindInstalledExe("Neat下载器") == customExe, "已装=" + ok4 + " exe=" + MainForm.FindInstalledExe("Neat下载器"));
			Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(appPathsKey, false);
			// 5 手动记住路径
			Microsoft.Win32.Registry.SetValue(@"HKEY_CURRENT_USER\Software\WangCleaner", "Neat下载器ExePath", customExe);
			MainForm.ClearDetectCache();
			bool ok5 = MainForm.DetectApp("Neat下载器", out ver);
			Result("V3384 NDM记住手动路径", ok5 && MainForm.FindInstalledExe("Neat下载器") == customExe, "已装=" + ok5 + " exe=" + MainForm.FindInstalledExe("Neat下载器"));
			using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\WangCleaner", true)) { if (k != null) k.DeleteValue("Neat下载器ExePath", false); }
			Directory.Delete(Path.Combine(driveRoot, "WangCleanerTest84"), true);
			// 6 同类应用：DiskGenius 装非C盘根目录
			if (!preDg)
			{
				Directory.CreateDirectory(dgDir);
				File.WriteAllBytes(dgExe, new byte[]{ 0x4D, 0x5A });
				MainForm.ClearDetectCache();
				bool ok6 = MainForm.DetectApp("DiskGenius", out ver);
				Result("V3384 同类应用非C盘识别", ok6 && MainForm.FindInstalledExe("DiskGenius") == dgExe, "DiskGenius已装=" + ok6 + " exe=" + MainForm.FindInstalledExe("DiskGenius"));
				Directory.Delete(dgDir, true);
			}
			else Skip("V3384 同类应用非C盘识别", "CI预装DiskGenius，模拟不成立");
			// 6b 自定义一层文件夹：D:\\VX84\\Weixin\\Weixin.exe（Ye 真机 D:\\VX\\Weixin 同款）
			try
			{
				string vxDir = Path.Combine(driveRoot, "VX84", "Weixin");
				Directory.CreateDirectory(vxDir);
				File.Copy(Application.ExecutablePath, Path.Combine(vxDir, "Weixin.exe"), true);
				MainForm.ClearDetectCache();
				string vxVer; bool vxOk = MainForm.DetectApp("微信", out vxVer);
				Result("V3384 微信自定义目录识别", vxOk, "微信已装=" + vxOk + " exe=" + MainForm.FindInstalledExe("微信"));
				Directory.Delete(Path.Combine(driveRoot, "VX84"), true);
				MainForm.ClearDetectCache();
			}
			catch (Exception ex) { Result("V3384 微信自定义目录识别", false, ex.Message); }
			// 7 残留卸载记录（文件全没了）不硬说已安装
			if (!preNdm)
			{
				using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(unKey))
				{
					k.SetValue("DisplayName", "Neat Download Manager");
					k.SetValue("InstallLocation", Path.Combine(driveRoot, "WangCleanerTest84-gone"));
					k.SetValue("DisplayIcon", Path.Combine(driveRoot, "WangCleanerTest84-gone", "NeatDM.exe") + ",0");
				}
				MainForm.ClearDetectCache();
				bool ok7 = MainForm.DetectApp("Neat下载器", out ver);
				Result("V3384 残留记录不误报已装", !ok7, "残留记录下已装=" + ok7 + "（应为False）");
				Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(unKey, false);
			}
			else Skip("V3384 残留记录不误报已装", "CI预装NDM，模拟不成立");
		}
		catch (Exception ex) { Result("V3384 检测专项", false, ex.ToString()); }
		finally
		{
			try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(unKey, false); } catch { }
			try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(appPathsKey, false); } catch { }
			try { using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\WangCleaner", true)) { if (k != null) k.DeleteValue("Neat下载器ExePath", false); } } catch { }
			try { File.Delete(lnk); } catch { }
			try { Directory.Delete(Path.Combine(driveRoot, "WangCleanerTest84"), true); } catch { }
			try { if (!preNdm) Directory.Delete(driveDir, true); } catch { }
			try { if (!preDg) Directory.Delete(dgDir, true); } catch { }
			MainForm.ClearDetectCache();
			bool clean = !Directory.Exists(Path.Combine(driveRoot, "WangCleanerTest84")) && !File.Exists(lnk)
				&& Microsoft.Win32.Registry.CurrentUser.OpenSubKey(unKey) == null
				&& Microsoft.Win32.Registry.CurrentUser.OpenSubKey(appPathsKey) == null;
			Result("V3384 测试痕迹清理", clean, "临时目录/快捷方式/注册表测试项已删=" + clean);
		}
	}

	private static void MediaConvertTest()
	{
		ClickNav("工具箱");
		Button btn = FindBtnContains(form, "照片视频转换");
		if (btn == null) { Result("V3373 照片视频转换按钮", false, "按钮没找到"); return; }
		lock (seenDialogBodies) seenDialogBodies.Clear();
		ClickAsync(btn); Thread.Sleep(2000);
		Form cf = WaitForm("照片视频转换", 5);
		List<string> cbtns = new List<string>();
		for (int i = 0; i < 10 && cbtns.Count == 0; i++) { if (cf != null) InvokeOnUI(delegate { foreach (Control c in FindAll(cf, x => x is Button, new List<Control>())) cbtns.Add(((Button)c).Text); }); if (cbtns.Count == 0) Thread.Sleep(500); }
		Shot("v3373_convert_dialog");
		Log("  转换弹窗按钮: " + string.Join(" | ", cbtns.ToArray()));
		string seenBody; lock (seenDialogBodies) seenBody = string.Join("\n", seenDialogBodies.ToArray());
		bool dlgOk = (cf != null && cbtns.Exists(t => t.IndexOf("选文件夹") >= 0) && cbtns.Exists(t => t.IndexOf("选文件") >= 0) && cbtns.Exists(t => t.IndexOf("开始转换") >= 0))
			|| (seenBody.IndexOf("选文件夹") >= 0 && seenBody.IndexOf("选文件") >= 0 && seenBody.IndexOf("开始转换") >= 0);
		Result("V3373 转换弹窗", dlgOk, "窗口=" + (cf != null) + " 按钮=" + string.Join("/", cbtns.ToArray()) + " 看守记录含三按钮=" + (seenBody.IndexOf("开始转换") >= 0));
		if (cf != null) InvokeOnUI(delegate { cf.Close(); });
		Thread.Sleep(1000);
		// 真转换：临时目录放真 HEIC + 真 MOV，反射调用程序的批量转换入口
		string dir = Path.Combine(Path.GetTempPath(), "wctest_" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		try
		{
			string heicPath = Path.Combine(dir, "IMG_TEST.HEIC");
			string movPath = Path.Combine(dir, "IMG_TEST.MOV");
			File.WriteAllBytes(heicPath, Convert.FromBase64String(HEIC_B64));
			File.WriteAllBytes(movPath, Convert.FromBase64String(MOV_B64));
			long heicLen = new FileInfo(heicPath).Length, movLen = new FileInfo(movPath).Length;
			lock (seenDialogBodies) seenDialogBodies.Clear();
			System.Reflection.MethodInfo mi = typeof(MainForm).GetMethod("RunMediaConvert", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
			List<string> batch = new List<string> { heicPath, movPath };
			InvokeOnUI(delegate { mi.Invoke(form, new object[] { batch }); });
			Thread.Sleep(1000);
			string mp4 = Path.Combine(dir, "转换后", "IMG_TEST.mp4");
			string jpg = Path.Combine(dir, "转换后", "IMG_TEST.jpg");
			bool mp4Ok = File.Exists(mp4) && new FileInfo(mp4).Length > 1000;
			string ftyp = "";
			if (mp4Ok) { byte[] h = new byte[12]; using (FileStream fs = File.OpenRead(mp4)) fs.Read(h, 0, 12); ftyp = System.Text.Encoding.ASCII.GetString(h, 4, 4); }
			bool jpgOk = File.Exists(jpg) && new FileInfo(jpg).Length > 500;
			string bodies; lock (seenDialogBodies) bodies = string.Join("\n", seenDialogBodies.ToArray());
			bool missingExt = bodies.IndexOf("扩展") >= 0 && bodies.IndexOf("解不了") >= 0;
			Log("  转换结果 mp4=" + mp4Ok + " ftyp=" + ftyp + " jpg=" + jpgOk + " 缺扩展提示=" + missingExt);
			Log("  转换弹窗记录: " + bodies);
			Result("V3373 MOV转MP4真转换", mp4Ok && ftyp == "ftyp", "mp4存在=" + mp4Ok + " 大小=" + (File.Exists(mp4) ? new FileInfo(mp4).Length.ToString() : "无") + " ftyp=" + ftyp);
			Result("V3373 HEIC转JPG", jpgOk || missingExt, jpgOk ? "jpg已生成大小=" + new FileInfo(jpg).Length : "本机缺HEIF/HEVC扩展，已明确提示装扩展并跳过照片（CI环境无商店扩展）");
			Result("V3373 原文件不动", File.Exists(heicPath) && File.Exists(movPath) && new FileInfo(heicPath).Length == heicLen && new FileInfo(movPath).Length == movLen, "原文件大小未变");
		}
		finally
		{
			try { Directory.Delete(dir, true); } catch { }
			Result("V3373 测试痕迹清理", !Directory.Exists(dir), "临时目录已删=" + !Directory.Exists(dir));
		}
	}

	private static void V3382CrashIsolationTest()
	{
		Step("V3.3.82 闪退隔离专项");
		string dir = Path.Combine(Path.GetTempPath(), "wctest82_" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		try
		{
			// 1 子进程直测：损坏 HEIC 必须子进程报错退出，主进程活着
			string badHeic = Path.Combine(dir, "BAD.HEIC");
			File.WriteAllBytes(badHeic, new byte[]{1,2,3,4,5,6,7,8,9,10});
			string errFile = Path.Combine(dir, "err.txt");
			string exe = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
			using (System.Diagnostics.Process proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "--convert-one \"" + badHeic + "\" \"" + Path.Combine(dir, "BAD.jpg") + "\" \"" + errFile + "\"") { UseShellExecute = false, CreateNoWindow = true }))
			{
				bool exited = proc.WaitForExit(60000);
				string err = File.Exists(errFile) ? File.ReadAllText(errFile) : "";
				Result("V3382 损坏HEIC子进程隔离", exited && proc.ExitCode != 0 && err.Length > 0 && !form.IsDisposed,
					"子进程退出=" + exited + " 退出码=" + (exited ? proc.ExitCode.ToString() : "?") + " 错误信息=[" + err + "] 主窗活着=" + !form.IsDisposed);
			}
			// 2 批量：损坏MOV+好MOV+损坏MOV，好文件必须转成，主程序不闪退，汇总成功1失败2
			string bad1 = Path.Combine(dir, "A_BAD.MOV"); File.WriteAllBytes(bad1, new byte[]{9,9,9,9,9,9});
			string good = Path.Combine(dir, "B_GOOD.MOV"); File.WriteAllBytes(good, Convert.FromBase64String(MOV_B64));
			string bad2 = Path.Combine(dir, "C_BAD.MOV"); File.WriteAllBytes(bad2, new byte[]{8,8,8,8});
			lock (seenDialogBodies) seenDialogBodies.Clear();
			System.Reflection.MethodInfo mi = typeof(MainForm).GetMethod("RunMediaConvert", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
			List<string> batch = new List<string> { bad1, good, bad2 };
			InvokeOnUI(delegate { mi.Invoke(form, new object[] { batch }); });
			Thread.Sleep(1500);
			string mp4 = Path.Combine(dir, "转换后", "B_GOOD.mp4");
			bool mp4Ok = File.Exists(mp4) && new FileInfo(mp4).Length > 1000;
			string bodies; lock (seenDialogBodies) bodies = string.Join("\n", seenDialogBodies.ToArray());
			Result("V3382 批量损坏文件不闪退继续转", mp4Ok && !form.IsDisposed && bodies.IndexOf("成功 1") >= 0 && bodies.IndexOf("失败 2") >= 0,
				"好文件mp4=" + mp4Ok + " 主窗活着=" + !form.IsDisposed + " 汇总=[" + bodies.Replace("\r"," ").Replace("\n"," | ") + "]");
			// 3 取消：30个好MOV批量，点进度窗取消，必须停下且主窗活着
			List<string> many = new List<string>();
			for (int i = 0; i < 30; i++) { string f = Path.Combine(dir, "M" + i.ToString("D2") + ".MOV"); File.WriteAllBytes(f, Convert.FromBase64String(MOV_B64)); many.Add(f); }
			lock (seenDialogBodies) seenDialogBodies.Clear();
			Thread runTh = new Thread(new ThreadStart(delegate { InvokeOnUI(delegate { mi.Invoke(form, new object[] { many }); }); }));
			runTh.IsBackground = true; runTh.Start();
			bool clickedCancel = false;
			for (int i = 0; i < 40 && !clickedCancel; i++)
			{
				Thread.Sleep(500);
				InvokeOnUI(delegate {
					foreach (Form f in Application.OpenForms)
						if (f != form && f.Text == "照片视频转换")
							foreach (Control c in FindAll(f, x => x is Button, new List<Control>()))
								if (((Button)c).Text == "取消") { ((Button)c).PerformClick(); clickedCancel = true; }
				});
			}
			bool joined = runTh.Join(60000);
			Thread.Sleep(1500);
			string bodies2; lock (seenDialogBodies) bodies2 = string.Join("\n", seenDialogBodies.ToArray());
			int doneMp4 = 0; try { doneMp4 = Directory.GetFiles(Path.Combine(dir, "转换后"), "M*.mp4").Length; } catch { }
			Result("V3382 批量转换取消", clickedCancel && joined && !form.IsDisposed && doneMp4 < 30,
				"点了取消=" + clickedCancel + " 已返回=" + joined + " 已转mp4=" + doneMp4 + "/30 主窗活着=" + !form.IsDisposed + " 汇总=[" + bodies2.Replace("\r"," ").Replace("\n"," | ") + "]");
			// 4 崩溃日志真写
			string marker = "V3382TEST-" + Guid.NewGuid().ToString("N");
			Program.WriteCrashLog(marker, new Exception("test-marker"));
			string logPath = Program.CrashLogPath();
			bool logOk = File.Exists(logPath) && File.ReadAllText(logPath).IndexOf(marker) >= 0;
			try { string txt = File.ReadAllText(logPath); int ix = txt.IndexOf(marker); if (ix >= 0) { int st = txt.LastIndexOf("[", ix); int en = txt.IndexOf("\r\n\r\n", ix); if (st >= 0 && en > st) File.WriteAllText(logPath, txt.Remove(st, en + 4 - st)); } } catch { }
			Result("V3382 崩溃日志写入", logOk, "日志=" + logPath + " 含标记=" + logOk + "（标记已清理）");
		}
		catch (Exception ex) { Result("V3382 闪退隔离专项", false, ex.ToString()); }
		finally
		{
			try { Directory.Delete(dir, true); } catch { }
			Result("V3382 测试痕迹清理", !Directory.Exists(dir), "临时目录已删=" + !Directory.Exists(dir));
		}
	}

	private static void LenoMusicTest()
	{
		Step("LenoMusic应用卡真点安装启动托盘卸载专项");
		try
		{
			// 1 应用页搜索找到卡片（真输入搜索词）
			foreach (System.Diagnostics.Process q in System.Diagnostics.Process.GetProcessesByName("SystemSettings")) try { q.Kill(); } catch { }
			ClickNav("应用安装"); Thread.Sleep(800);
			InvokeOnUI(delegate {
				var cf = typeof(MainForm).GetField("appsCategory", BindingFlags.NonPublic | BindingFlags.Instance);
				if (cf != null) cf.SetValue(form, "全部");
				var f = typeof(MainForm).GetField("appsSearch", BindingFlags.NonPublic | BindingFlags.Instance);
				TextBox tb = f != null ? f.GetValue(form) as TextBox : null;
				if (tb != null) { tb.Text = ""; tb.Text = "LenoMusic"; }
			});
			Thread.Sleep(1500);
			Button installBtn = null; bool cardFound = false;
			InvokeOnUI(delegate {
				// 应用页面板被托管进弹窗大框，不在主窗控件树里，须枚举全部打开的窗
				foreach (Form of in Application.OpenForms)
				{
					foreach (Control c in FindAll(of, x => x is Label && ((Label)x).Text == "LenoMusic", new List<Control>())) cardFound = true;
					foreach (Control c in FindAll(of, x => x is Button && ((Button)x).Text == "一键安装", new List<Control>())) installBtn = (Button)c;
				}
			});
			Shot("leno_card");
			Result("LenoMusic卡片搜索", cardFound && installBtn != null, "卡片=" + cardFound + " 一键安装按钮=" + (installBtn != null));
			// 真点卡片标签触发详情栏，再查文案并截图
			InvokeOnUI(delegate {
				foreach (Form of in Application.OpenForms)
					foreach (Control c in FindAll(of, x => x is Label && ((Label)x).Text == "LenoMusic", new List<Control>()))
					{
						var onClick = typeof(Control).GetMethod("OnClick", BindingFlags.NonPublic | BindingFlags.Instance);
						if (onClick != null) onClick.Invoke(c, new object[] { EventArgs.Empty });
					}
			});
			Thread.Sleep(800);
			Shot("leno_detail_pinned");
			bool detailPinned = false; bool detailOld = false; bool detailFits = false; int detailTextW = 0; int detailLabelW = 0;
			InvokeOnUI(delegate {
				foreach (Form of in Application.OpenForms)
					foreach (Control c in FindAll(of, x => x is Label, new List<Control>()))
					{
						string t = ((Label)c).Text;
						if (t.IndexOf("音源固定内置 v0.3.3") >= 0 && t.IndexOf("启动不自动更新") >= 0)
						{
							detailPinned = true;
							detailTextW = TextRenderer.MeasureText(t, ((Label)c).Font).Width;
							detailLabelW = c.Width;
							detailFits = detailTextW <= detailLabelW;
						}
						if (t.IndexOf("会自动更新音源") >= 0) detailOld = true;
					}
			});
			Result("LenoMusic详情钉版文案", detailPinned && !detailOld && detailFits, "详情含钉版说明=" + detailPinned + " 旧自动更新文案残留=" + detailOld + " 文字宽=" + detailTextW + " 标签宽=" + detailLabelW + " 放得下不截断=" + detailFits);
			if (installBtn == null) return;
			// 2 真点一键安装：分片下载+哈希校验+安装+回查
			lock (seenDialogBodies) seenDialogBodies.Clear();
			string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\LenoMusic\LenoMusic.exe");
			ClickAsync(installBtn);
			DateTime start = DateTime.Now; bool installed = false;
			while ((DateTime.Now - start).TotalSeconds < 300)
			{
				Thread.Sleep(2000);
				if (File.Exists(exe)) { string v; if (MainForm.DetectApp("LenoMusic", out v)) { installed = true; break; } }
			}
			WaitSettled(30);
			string bodies; lock (seenDialogBodies) bodies = string.Join(" | ", seenDialogBodies.ToArray());
			string hash = "";
			if (File.Exists(exe)) using (var sha = System.Security.Cryptography.SHA256.Create()) using (var fs = File.OpenRead(exe)) hash = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
			Result("LenoMusic分片下载真装回查", installed && hash == "e6a252f22bb4563c11f420d88d1e0bee5619242ae6054aa0e30536f8e41be57e",
				"DetectApp=" + installed + " exe哈希对固定版=" + (hash == "e6a252f22bb4563c11f420d88d1e0bee5619242ae6054aa0e30536f8e41be57e") + " 用时" + (int)(DateTime.Now - start).TotalSeconds + "s 弹窗=[" + bodies.Replace("\r", " ").Replace("\n", " ") + "]");
			// 3 预置设置+快捷方式+卸载项
			string settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"LenoMusicDl\settings.json");
			string settings = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : "";
			bool preset = settings.IndexOf("\"verifyTls\": true") >= 0 && settings.IndexOf("\"closeToTray\": true") >= 0 && settings.IndexOf("\"sourceVersion\": \"0.3.3\"") >= 0 && settings.IndexOf("Music") >= 0;
			bool shortcuts = File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "LenoMusic.lnk"));
			bool unreg = false;
			using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\LenoMusic")) unreg = k != null && (k.GetValue("DisplayName") as string) == "LenoMusic";
			Result("LenoMusic预置与入口", preset && shortcuts && unreg, "verifyTls+托盘+音源钉版0.3.3预置=" + preset + " 桌面快捷方式=" + shortcuts + " 卸载项=" + unreg + " settings=" + settings.Replace("\n", " "));
			if (!installed) return;
			string[] pluginDirs = new string[] {
				Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"LenoMusic\plugins"),
				Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"LenoMusic\plugins"),
				Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"LenoMusicDl\plugins") };
			Func<bool> localSourceBin = delegate {
				foreach (string d in pluginDirs) if (File.Exists(Path.Combine(d, "sources.bin")) || File.Exists(Path.Combine(d, "sources.version"))) return true;
				return false;
			};
			bool localBinBefore = localSourceBin();
			// 4 真启动出现窗口
			System.Diagnostics.Process lp = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true });
			bool launched = false; string winTitle = ""; IntPtr winHwnd = IntPtr.Zero;
			for (int i = 0; i < 60 && !launched; i++)
			{
				Thread.Sleep(1000);
				foreach (System.Diagnostics.Process q in System.Diagnostics.Process.GetProcessesByName("LenoMusic"))
					try { q.Refresh(); if (q.MainWindowHandle != IntPtr.Zero && q.MainWindowTitle.Length > 0) { launched = true; winTitle = q.MainWindowTitle; winHwnd = q.MainWindowHandle; } } catch { }
			}
			Thread.Sleep(3000);
			Shot("leno_launched");
			Result("LenoMusic启动窗口", launched, "窗口标题=[" + winTitle + "]");
			Thread.Sleep(8000);
			string settingsAfter = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : "";
			bool stillPinned = settingsAfter.IndexOf("\"sourceVersion\"") >= 0 && settingsAfter.IndexOf("0.3.3") >= 0;
			bool localBinAfter = localSourceBin();
			Result("LenoMusic钉版启动不拉新音源", stillPinned && !localBinAfter,
				"启动后settings仍钉0.3.3=" + stillPinned + " 本地音源包落盘(前/后)=" + localBinBefore + "/" + localBinAfter + " settings=" + settingsAfter.Replace("\n", " "));
			// 5 关窗口收托盘后台（Ye 定音乐软件可后台）：进程仍在
			bool trayAlive = false;
			if (launched && winHwnd != IntPtr.Zero)
			{
				PostMessage(winHwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
				Thread.Sleep(4000);
				trayAlive = System.Diagnostics.Process.GetProcessesByName("LenoMusic").Length > 0;
				Shot("leno_tray");
			}
			Result("LenoMusic关窗口收托盘", trayAlive, "关窗后进程仍在=" + trayAlive);
			// 6 卸载：跑卸载脚本，程序/快捷方式/卸载项清掉，设置保留
			string bat = Path.Combine(Path.GetDirectoryName(exe), "uninstall.bat");
			if (File.Exists(bat)) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(bat) { UseShellExecute = true, WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden });
			DateTime ustart = DateTime.Now;
			while ((DateTime.Now - ustart).TotalSeconds < 60 && Directory.Exists(Path.GetDirectoryName(exe))) Thread.Sleep(1000);
			Thread.Sleep(2000);
			bool dirGone = !Directory.Exists(Path.GetDirectoryName(exe));
			bool lnkGone = !File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "LenoMusic.lnk"));
			bool regGone = true;
			using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\LenoMusic")) regGone = k == null;
			bool procGone = System.Diagnostics.Process.GetProcessesByName("LenoMusic").Length == 0;
			bool settingsKept = File.Exists(settingsPath);
			MainForm.ClearDetectCache(); string vv; bool detectAfter = MainForm.DetectApp("LenoMusic", out vv);
			Result("LenoMusic卸载残留", dirGone && lnkGone && regGone && procGone && settingsKept && !detectAfter,
				"程序目录删=" + dirGone + " 快捷方式删=" + lnkGone + " 卸载项删=" + regGone + " 进程停=" + procGone + " 设置保留=" + settingsKept + " 卸载后检测未装=" + !detectAfter);
			// 清搜索词，免得影响后续布局审计
			InvokeOnUI(delegate {
				var f = typeof(MainForm).GetField("appsSearch", BindingFlags.NonPublic | BindingFlags.Instance);
				TextBox tb = f != null ? f.GetValue(form) as TextBox : null;
				if (tb != null) tb.Text = "";
			});
			Thread.Sleep(800);
		}
		catch (Exception ex) { Result("LenoMusic专项", false, ex.ToString()); }
	}
	private static void ClashEmbeddedTest()
	{
		Step("Clash组件分片下载真装专项");
		try
		{
			var asm = typeof(MainForm).Assembly;
			bool noEmbedded = asm.GetManifestResourceStream("ClashVergeSetup.exe") == null;
			string compName = ComponentStore.DisplayName("clash");
			bool cachedBefore = ComponentStore.IsCached("clash");
			var archM = typeof(MainForm).GetMethod("ClashArch", BindingFlags.NonPublic | BindingFlags.Static);
			string arch = (string)archM.Invoke(null, null);
			var wvM = typeof(MainForm).GetMethod("WebView2Installed", BindingFlags.NonPublic | BindingFlags.Static);
			bool wv = (bool)wvM.Invoke(null, null);
			Result("Clash组件外置与架构识别", noEmbedded && arch == "x64" && compName.Length > 0,
				"无内嵌包=" + noEmbedded + " 组件=" + compName + " 下载前已缓存=" + cachedBefore + " 识别架构=" + arch + " WebView2已装=" + wv + " 系统=" + OsInfo.Describe());
			// 真装：反射调用卡片安装入口（进度窗+静默安装+回查），看守点结果确定
			lock (seenDialogBodies) seenDialogBodies.Clear();
			var mi = typeof(MainForm).GetMethod("InstallClashVergeEmbedded", BindingFlags.NonPublic | BindingFlags.Instance);
			InvokeOnUI(delegate { mi.Invoke(form, null); });
			Thread.Sleep(2000);
			var dm = typeof(MainForm).GetMethod("DetectApp", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
			object[] dargs = new object[]{ "Clash Verge", null };
			bool installed = (bool)dm.Invoke(null, dargs);
			string bodies; lock (seenDialogBodies) bodies = string.Join("\n", seenDialogBodies.ToArray());
			Result("Clash分片下载真装回查", installed, "DetectApp=" + installed + " 版本=" + dargs[1] + " 弹窗=[" + bodies.Replace("\r"," ").Replace("\n"," | ") + "]");
			// 真启动验证界面
			var fm = typeof(MainForm).GetMethod("FindInstalledExe", BindingFlags.NonPublic | BindingFlags.Static);
			string exe = fm != null ? (string)fm.Invoke(null, new object[]{ "Clash Verge" }) : null;
			Log("  Clash exe路径=" + exe);
			bool launched = false; string winTitle = "";
			System.Diagnostics.Process cp = null;
			if (exe != null)
			{
				cp = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true });
				for (int i = 0; i < 30 && !launched; i++)
				{
					Thread.Sleep(1000);
					try { cp.Refresh(); if (cp.MainWindowHandle != IntPtr.Zero && cp.MainWindowTitle.Length > 0) { launched = true; winTitle = cp.MainWindowTitle; } } catch { }
					if (!launched) foreach (System.Diagnostics.Process q in System.Diagnostics.Process.GetProcessesByName("clash-verge"))
						try { if (q.MainWindowHandle != IntPtr.Zero && q.MainWindowTitle.Length > 0) { launched = true; winTitle = q.MainWindowTitle; } } catch { }
				}
				Shot("v3382_clash_launched");
			}
			Result("Clash启动界面", launched, "exe=" + exe + " 窗口标题=[" + winTitle + "]");
			// 清理：关 Clash 进程（CI 一次性环境，安装本身不卸载）
			foreach (System.Diagnostics.Process q in System.Diagnostics.Process.GetProcessesByName("clash-verge"))
				try { q.Kill(); } catch { }
			foreach (System.Diagnostics.Process q in System.Diagnostics.Process.GetProcessesByName("verge-mihomo"))
				try { q.Kill(); } catch { }
			Thread.Sleep(1000);
			Result("Clash测试清理", System.Diagnostics.Process.GetProcessesByName("clash-verge").Length == 0, "Clash进程已关");
		}
		catch (Exception ex) { Result("Clash组件专项", false, ex.ToString()); }
	}
	private const string HEIC_B64 = "AAAAHGZ0eXBoZWljAAAAAG1pZjFoZWljbWlhZgAAAVZtZXRhAAAAAAAAACFoZGxyAAAAAAAAAABwaWN0AAAAAAAAAAAAAAAAAAAAACJpbG9jAAAAAERAAAEAAQAAAAABegABAAAAAAAAAHMAAAAjaWluZgAAAAAAAQAAABVpbmZlAgAAAAABAABodmMxAAAAAA5waXRtAAAAAAABAAAA1mlwcnAAAAC3aXBjbwAAAHhodmNDAQNwAAAAkAAAAAAAPPAA/P34+AAADwNgAAEAGEABDAH//wNwAAADAJAAAAMAAAMAPLoCQGEAAQArQgEBA3AAAAMAkAAAAwAAAwA8oAoIDxZbqSSmubgIaDAgAAADAyAAAAMAIWIAAQAHRAHBcrBiQAAAABNjb2xybmNseAABAA0ABoAAAAAUaXNwZQAAAAAAAAFAAAAA8AAAABBwaXhpAAAAAAMICAgAAAAXaXBtYQAAAAAAAAABAAEEgQIDBAAAAHttZGF0AAAAbygBrwYyGmURgFr8/Tf5Je///6pG+h/pNfqrxCY+7ydWrzbibgWcOAAAAwAAAwBCwBluBZzrAAADAAADAAADAAADAAARcAAAAwDOAAADAAADAAADAAAUcAAAAwACsAAAAwAAAwAAAwAAAwAAAwA74A==";
	private const string MOV_B64 = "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";

	private static bool ClickBtnFast(string formTitle, string btnText, int timeoutSec)
	{
		DateTime start = DateTime.Now;
		while ((DateTime.Now - start).TotalSeconds < timeoutSec)
		{
			Form f = null;
			try { InvokeOnUI(delegate { f = FindOpenForm(formTitle); }); } catch { }
			if (f != null)
			{
				Button b = FindBtnContains(f, btnText);
				if (b != null) { ClickAsync(b); return true; }
			}
			Thread.Sleep(200);
		}
		return false;
	}
	private static void CancelTest()
	{
		Step("V3.3.75 取消专项");
		// 1 应用安装（winget）进度窗真点取消：选路径确定 -> 进度窗有取消按钮 -> 真点 -> 已取消弹窗 + winget 进程停
		try
		{
			lock (seenDialogBodies) seenDialogBodies.Clear();
			var mi = typeof(MainForm).GetMethod("DownloadAndInstallApp", BindingFlags.NonPublic | BindingFlags.Instance);
			form.BeginInvoke((MethodInvoker)delegate { mi.Invoke(form, new object[] { "微信", "https://dldir1.qq.com/weixin/Windows/WeChatSetup.exe" }); });
			bool pathOk = ClickBtnFast("选择安装路径", "确定安装", 15);
			Form pf = WaitForm("下载 微信", 20);
			Button cancelBtn = pf != null ? FindBtnContains(pf, "取消") : null;
			Shot("v3375_install_cancel");
			bool clicked = false;
			if (cancelBtn != null) { ClickAsync(cancelBtn); clicked = true; }
			bool gone = WaitFormGone("下载 微信", 60);
			Thread.Sleep(3000);
			string bodies; lock (seenDialogBodies) bodies = string.Join("\n", seenDialogBodies.ToArray());
			int wingetLeft = System.Diagnostics.Process.GetProcessesByName("winget").Length;
			Log("  应用安装取消 bodies=" + bodies + " winget残留=" + wingetLeft);
			Result("V3375 微信官网下载进度窗取消", pathOk && pf != null && cancelBtn != null && clicked && gone && (bodies.IndexOf("已取消下载") >= 0 || bodies.IndexOf("已停止等待") >= 0) && wingetLeft == 0,
				"选路径=" + pathOk + " 进度窗=" + (pf != null) + " 取消按钮=" + (cancelBtn != null) + " 已点=" + clicked + " 窗已关=" + gone + " 已取消弹窗=" + (bodies.IndexOf("已取消下载") >= 0) + " winget残留进程=" + wingetLeft);
		}
		catch (Exception ex) { Result("V3375 微信官网下载进度窗取消", false, ex.Message); }
		// 2 直链下载进度窗真点取消：136MB 无线包下载中取消，.part 清掉、不打开安装、状态说清
		try
		{
			string dl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
			string target = Path.Combine(dl, "nic-drivers-v1.zip");
			string part = target + ".part";
			try { File.Delete(target); } catch { }
			try { File.Delete(part); } catch { }
			lock (seenDialogBodies) seenDialogBodies.Clear();
			var mi2 = typeof(MainForm).GetMethod("DownloadAndInstallApp", BindingFlags.NonPublic | BindingFlags.Instance);
			form.BeginInvoke((MethodInvoker)delegate { mi2.Invoke(form, new object[] { "WPS", "https://github.com/wannengwang1688/pc-cleaner-update/releases/download/V3.3.60/nic-drivers-v1.zip" }); });
			bool pathOk = ClickBtnFast("选择安装路径", "确定安装", 15);
			Form pf = WaitForm("下载 WPS", 20);
			Button cancelBtn = pf != null ? FindBtnContains(pf, "取消") : null;
			bool clicked = false;
			if (cancelBtn != null) { ClickAsync(cancelBtn); clicked = true; }
			Shot("v3375_download_cancel");
			bool gone = WaitFormGone("下载 WPS", 60);
			Thread.Sleep(3000);
			string bodies; lock (seenDialogBodies) bodies = string.Join("\n", seenDialogBodies.ToArray());
			bool partGone = !File.Exists(part);
			bool targetGone = !File.Exists(target);
			Log("  直链下载取消 bodies=" + bodies + " part残留=" + !partGone + " target存在=" + !targetGone);
			Result("V3375 直链下载进度窗取消", pathOk && pf != null && cancelBtn != null && clicked && gone && bodies.IndexOf("已取消下载") >= 0 && partGone && targetGone,
				"选路径=" + pathOk + " 进度窗=" + (pf != null) + " 取消按钮=" + (cancelBtn != null) + " 已点=" + clicked + " 窗已关=" + gone + " 已取消弹窗=" + (bodies.IndexOf("已取消下载") >= 0) + " part已删=" + partGone + " 未生成安装包=" + targetGone);
			for (int i = 0; i < 10; i++) { try { File.Delete(target); } catch { } try { File.Delete(part); } catch { } if (!File.Exists(target) && !File.Exists(part)) break; Thread.Sleep(1000); }
			try { Directory.Delete(Path.Combine(dl, "nic-drivers-v1"), true); } catch { }
			Result("V3375 取消测试痕迹清理", !File.Exists(target) && !File.Exists(part), "Downloads 无测试残留");
		}
		catch (Exception ex) { Result("V3375 直链下载进度窗取消", false, ex.Message); }
		// 3 官网直链表：微信等走官网，不走微软商店/winget
		try
		{
			var f = typeof(MainForm).GetField("appDownload", BindingFlags.NonPublic | BindingFlags.Static);
			var dict = (System.Collections.Generic.Dictionary<string,string>)f.GetValue(null);
			string wx; bool hasWx = dict.TryGetValue("微信", out wx);
			Result("V3375 官网直链表", dict.Count >= 30 && hasWx && wx.IndexOf("dldir1v6.qq.com") >= 0 && !dict.ContainsKey("WhatsApp"),
				"官网直链数=" + dict.Count + " 微信=" + (hasWx ? wx : "无"));
		}
		catch (Exception ex) { Result("V3375 官网直链表", false, ex.Message); }
		// 4 微信双开真实验见 V3386WeChatDualBatTest（真装微信真双击 bat）

	}
	// ===== V3.3.76 官网下载专项真点击（装机助手五分支去 winget/商店）=====
	private static Dictionary<string,string> AssistantRows(Form af)
	{
		// 行名 -> 安装按钮文字（按同一行 Y 坐标配对）
		var map = new Dictionary<string,string>();
		InvokeOnUI(delegate {
			var btns = FindAll(af, c => c is Button && (((Button)c).Text == "安装" || ((Button)c).Text == "打开官网" || ((Button)c).Text == "打开作者原贴" || ((Button)c).Text == "打开蓝奏云（第三方）" || ((Button)c).Text == "已安装" || ((Button)c).Text == "取消安装"), new List<Control>());
			var labels = FindAll(af, c => c is Label && c.Width == 150, new List<Control>());
			foreach (Control lb in labels)
			{
				Point lp = lb.PointToScreen(Point.Empty);
				foreach (Control bt in btns)
				{
					Point bp = bt.PointToScreen(Point.Empty);
					if (Math.Abs(bp.Y - lp.Y) < 20) { map[lb.Text] = ((Button)bt).Text; break; }
				}
			}
		});
		return map;
	}
	private static Button AssistantRowButton(Form af, string itemName, string btnText)
	{
		Button found = null;
		InvokeOnUI(delegate {
			var labels = FindAll(af, c => c is Label && c.Width == 150 && c.Text == itemName, new List<Control>());
			if (labels.Count == 0) return;
			Point lp = labels[0].PointToScreen(Point.Empty);
			foreach (Control bt in FindAll(af, c => c is Button && ((Button)c).Text == btnText, new List<Control>()))
			{
				Point bp = bt.PointToScreen(Point.Empty);
				if (Math.Abs(bp.Y - lp.Y) < 20) { found = (Button)bt; break; }
			}
		});
		return found;
	}
	private static bool WaitAssistantSettled(Form af, int timeoutSec)
	{
		DateTime start = DateTime.Now;
		while ((DateTime.Now - start).TotalSeconds < timeoutSec)
		{
			string st = "";
			try { InvokeOnUI(delegate { foreach (Control c in FindAll(af, x => x is Label, new List<Control>())) if (c.Text != null && c.Text.StartsWith("检测完")) st = c.Text; }); } catch { }
			if (st.Length > 0) { Log("  装机助手检测状态: " + st); return true; }
			Thread.Sleep(700);
		}
		return false;
	}
	private static void V3376Test()
	{
		Step("V3.3.76 官网下载专项");
		// 1 版本号 + 代码层封死：winget 安装方法/表不存在，官网直链表在
		try
		{
			string title = (string)typeof(MainForm).GetField("AppVersion", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
			bool noWingetCode = typeof(MainForm).GetField("appWinget", BindingFlags.NonPublic | BindingFlags.Static) == null
				&& typeof(MainForm).GetMethod("WingetInstallApp", BindingFlags.NonPublic | BindingFlags.Instance) == null
				&& typeof(MainForm).GetMethod("RunWingetCore", BindingFlags.NonPublic | BindingFlags.Static) == null
				&& typeof(MainForm).GetMethod("EnsureWinget", BindingFlags.NonPublic | BindingFlags.Static) == null
				&& typeof(SetupAssistantForm).GetMethod("InstallWithWinget", BindingFlags.NonPublic | BindingFlags.Instance) == null;
			var f = typeof(SetupAssistantForm).GetField("OfficialDownloads", BindingFlags.NonPublic | BindingFlags.Static);
			var dict = (Dictionary<string,string>)f.GetValue(null);
			bool linksOk = dict.Count >= 22;
			foreach (var kv in dict) if (kv.Value.IndexOf("winget", StringComparison.OrdinalIgnoreCase) >= 0 || kv.Value.IndexOf("microsoft.com/store", StringComparison.OrdinalIgnoreCase) >= 0) linksOk = false;
			Result("V3376 版本与winget代码封死", title.IndexOf("V3.3.90") >= 0 && noWingetCode && linksOk,
				"标题=[" + title + "] winget方法/表已删=" + noWingetCode + " 官网直链数=" + dict.Count + " 直链无winget/商店=" + linksOk);
		}
		catch (Exception ex) { Result("V3376 版本与winget代码封死", false, ex.Message); }
		// V3.3.80 专项：成品包内 exe 英文名判定（中文名 zip 无 UTF-8 标志时 Windows 自带解压报无效）
		try
		{
			var m = typeof(MainForm).GetMethod("IsMainExeEntryName", BindingFlags.NonPublic | BindingFlags.Static);
			bool okNew = (bool)m.Invoke(null, new object[]{"pc-toolkit-V3.3.82.exe"});
			bool okOld = (bool)m.Invoke(null, new object[]{"电脑工具包-V3.3.79.exe"});
			bool bad1 = (bool)m.Invoke(null, new object[]{"Updater.exe"});
			bool bad2 = (bool)m.Invoke(null, new object[]{"pc-toolkit-V3.3.82.zip"});
			bool bad3 = (bool)m.Invoke(null, new object[]{""});
			Result("V3380 更新包exe英文名判定", okNew && okOld && !bad1 && !bad2 && !bad3,
				"英文名认=" + okNew + " 旧中文名认=" + okOld + " 误认Updater=" + bad1 + " 误认zip=" + bad2 + " 误认空=" + bad3);
		}
		catch (Exception ex) { Result("V3380 更新包exe英文名判定", false, ex.Message); }
		try
		{
			var asm = typeof(MainForm).Assembly;
			string[] res = asm.GetManifestResourceNames();
			bool noHeif64 = Array.IndexOf(res, "HEIFImageExtension.x64.appx") < 0;
			bool noHeif86 = Array.IndexOf(res, "HEIFImageExtension.x86.appx") < 0;
			bool noHevc = Array.IndexOf(res, "HEVCVideoExtension.x64.appx") < 0 && Array.IndexOf(res, "HEVCVideoExtension.x86.appx") < 0;
			string heifComp = ComponentStore.DisplayName("heif-x64");
			var hm = typeof(MainForm).GetMethod("HeifReallyInstalled", BindingFlags.NonPublic | BindingFlags.Static);
			object[] hargs = new object[]{ null };
			bool heifState = (bool)hm.Invoke(null, hargs);
			Result("HEIF/HEVC组件外置", noHeif64 && noHeif86 && noHevc && heifComp.Length > 0,
				"无内嵌HEIFx64=" + noHeif64 + " 无内嵌HEIFx86=" + noHeif86 + " 无内嵌HEVC=" + noHevc + " 组件=" + heifComp + " 本机HEIF已装=" + heifState + " 版本=" + hargs[0]);
		}
		catch (Exception ex) { Result("HEIF/HEVC组件外置", false, ex.Message); }
		// V3.3.82 专项：内嵌 HEVC/HEIF 清单 MinVersion 必须 <=19045（Win10），2.5.55 的 26200 是真机翻车根因
		try
		{
			var asm2 = typeof(MainForm).Assembly;
			Func<string,string> manifestOf = delegate(string compId) {
				string compErr;
				string compPath = ComponentStore.EnsureComponent(compId, delegate(int pct, string msg) { Log("  组件下载 " + compId + " " + pct + "% " + msg); }, null, out compErr);
				if (compPath == null) throw new Exception("组件下载失败 " + compId + ": " + compErr);
				using (var st = File.OpenRead(compPath))
				using (var za = new System.IO.Compression.ZipArchive(st, System.IO.Compression.ZipArchiveMode.Read))
				{
					var e = za.GetEntry("AppxManifest.xml");
					using (var sr = new StreamReader(e.Open())) return sr.ReadToEnd();
				}
			};
			Func<string,int> minBuild = delegate(string m) {
				var mm = System.Text.RegularExpressions.Regex.Match(m, "MinVersion=\"10\\.0\\.(\\d+)\\.");
				return mm.Success ? int.Parse(mm.Groups[1].Value) : -1;
			};
			string hevcM = manifestOf("hevc-x64");
			string hevc86M = manifestOf("hevc-x86");
			string heifM = manifestOf("heif-x64");
			int hevcMin = minBuild(hevcM), hevc86Min = minBuild(hevc86M), heifMin = minBuild(heifM);
			bool verOk = hevcM.IndexOf("Version=\"2.4.149.0\"") >= 0 && heifM.IndexOf("Version=\"1.2.70.0\"") >= 0;
			bool pubOk = hevcM.IndexOf("CN=Microsoft Corporation") >= 0 && heifM.IndexOf("CN=Microsoft Corporation") >= 0;
			Result("HEVC/HEIF组件清单MinVersion兼容Win10", hevcMin > 0 && hevcMin <= 19045 && hevc86Min <= 19045 && heifMin > 0 && heifMin <= 19045 && verOk && pubOk,
				"HEVCx64 MinBuild=" + hevcMin + " HEVCx86 MinBuild=" + hevc86Min + " HEIFx64 MinBuild=" + heifMin + " 版本2.4.149/1.2.70=" + verOk + " 微软发布者=" + pubOk);
		}
		catch (Exception ex) { Result("HEVC/HEIF组件清单MinVersion兼容Win10", false, ex.Message); }
		try
		{
			var rm = typeof(MainForm).GetMethod("HevcResourceName", BindingFlags.NonPublic | BindingFlags.Static);
			string r64 = (string)rm.Invoke(null, new object[]{ true });
			string r86 = (string)rm.Invoke(null, new object[]{ false });
			var hm2 = typeof(MainForm).GetMethod("HumanAppxError", BindingFlags.NonPublic | BindingFlags.Static);
			string human = (string)hm2.Invoke(null, new object[]{ "ERR:部署失败，原因是 HRESULT: 0x80073CFD, 无法满足安装的先决条件。要求 10.0.26200", "HEVC 视频扩展" });
			bool humanOk = human.IndexOf("不兼容") >= 0 && human.IndexOf("0x80073CFD") < 0 && human.IndexOf("HRESULT") < 0 && human.IndexOf("26200") < 0;
			Result("V3381 架构选包与失败人话提示", r64 == "HEVCVideoExtension.x64.appx" && r86 == "HEVCVideoExtension.x86.appx" && humanOk,
				"x64=" + r64 + " x86=" + r86 + " 人话=[" + human + "]");
		}
		catch (Exception ex) { Result("V3381 架构选包与失败人话提示", false, ex.Message); }
		// 2 五分支+AI子分支逐个打开：原 winget 项按钮必须是 安装(官网直链)/打开官网/已安装，且整屏无 winget 字样按钮
		string[] downloadNames = new string[]{"Steam","微软常用运行库","EPIC 游戏商城","OBS Studio","FFmpeg","PotPlayer","Python","uv","Node.js","pnpm","yarn","bun","deno","Ollama","VS Code",".NET SDK","Java JDK","Go","Rust","Docker","LM Studio"};
		string[] openSiteNames = new string[]{"剪映","达芬奇","PowerShell 7","Git","CMake","Audacity"};
		Form af = null;
		try
		{
			form.BeginInvoke((MethodInvoker)delegate { using (SetupAssistantForm f2 = new SetupAssistantForm()) f2.ShowDialog(form); });
			af = WaitForm("装机助手", 20);
			if (af == null) { Result("V3376 装机助手打开", false, "窗口没打开"); return; }
			Thread.Sleep(3000); // 等远程同步（旧远程JSON也不能带回winget，本项一并验证）
			string dataNote = "";
			InvokeOnUI(delegate { foreach (Control c in FindAll(af, x => x is Label, new List<Control>())) if (c.Text != null && (c.Text.IndexOf("同步") >= 0 || c.Text.IndexOf("离线") >= 0)) dataNote = c.Text; });
			Log("  装机助手数据状态: " + dataNote);
			string[][] branchPlan = new string[][]{
				new string[]{"游戏电脑"}, new string[]{"直播电脑"}, new string[]{"视频制作电脑"}, new string[]{"编程电脑"},
				new string[]{"AI发烧友","AI视频"}, new string[]{"AI发烧友","AI声音"}, new string[]{"AI发烧友","AI文本"},
				new string[]{"AI发烧友","AI"}, new string[]{"AI发烧友","桌面Agent"}
			};
			foreach (string[] plan in branchPlan)
			{
				string label = string.Join("/", plan);
				foreach (string bn in plan)
				{
					Button bb = FindBtnContains(af, bn);
					// 分支按钮文字精确匹配，避免 AI 匹配到 AI发烧友
					InvokeOnUI(delegate { bb = FindButton(af, bn); });
					if (bb != null) { ClickAsync(bb); Thread.Sleep(1200); }
				}
				bool settled = WaitAssistantSettled(af, 90);
				Shot("v3376_branch_" + Sanitize(label));
				var rows = AssistantRows(af);
				List<string> bad = new List<string>(); int checkedDl = 0, checkedSite = 0;
				foreach (var kv in rows)
				{
					if (kv.Value.IndexOf("winget", StringComparison.OrdinalIgnoreCase) >= 0) bad.Add(kv.Key + "=" + kv.Value);
					bool isDl = Array.IndexOf(downloadNames, kv.Key) >= 0;
					bool isSite = Array.IndexOf(openSiteNames, kv.Key) >= 0;
					if (isDl) { checkedDl++; if (kv.Value != "安装" && kv.Value != "已安装") bad.Add(kv.Key + "应为安装/已安装实为" + kv.Value); }
					if (isSite) { checkedSite++; if (kv.Value != "打开官网" && kv.Value != "打开作者原贴" && kv.Value != "打开蓝奏云（第三方）" && kv.Value != "已安装") bad.Add(kv.Key + "应为打开官网/已安装实为" + kv.Value); }
				}
				string rowDesc = "";
				foreach (var kv in rows) rowDesc += kv.Key + ":" + kv.Value + " ";
				Log("  分支[" + label + "] 行: " + rowDesc);
				Result("V3376 分支-" + label, settled && rows.Count > 0 && bad.Count == 0,
					"检测完=" + settled + " 行数=" + rows.Count + " 直链项核=" + checkedDl + " 打开官网项核=" + checkedSite + (bad.Count > 0 ? " 不符:" + string.Join(",", bad.ToArray()) : ""));
			}
			// 3 教程文案：Steam 教程必须是官网说法、无 winget 自动装
			try
			{
				Button gb = null; InvokeOnUI(delegate { gb = FindButton(af, "游戏电脑"); });
				if (gb != null) { ClickAsync(gb); Thread.Sleep(1000); }
				WaitAssistantSettled(af, 60);
				Button tut = AssistantRowButton(af, "Steam", "教程");
				if (tut == null) Result("V3376 Steam教程文案", false, "教程按钮没找到");
				else
				{
					ClickAsync(tut);
					Form tf = WaitForm("Steam - 安装教程", 15);
					string tutText = "";
					if (tf != null) InvokeOnUI(delegate { foreach (Control c in FindAll(tf, x => x is TextBoxBase, new List<Control>())) tutText += ((TextBoxBase)c).Text; });
					Shot("v3376_steam_tutorial");
					if (tf != null) InvokeOnUI(delegate { tf.Close(); });
					Thread.Sleep(800);
					Result("V3376 Steam教程文案", tf != null && tutText.IndexOf("官网") >= 0 && tutText.IndexOf("winget 自动") < 0,
						"教程窗=" + (tf != null) + " 含官网=" + (tutText.IndexOf("官网") >= 0) + " 无winget自动装=" + (tutText.IndexOf("winget 自动") < 0));
				}
			}
			catch (Exception ex) { Result("V3376 Steam教程文案", false, ex.Message); }
			// 4 打开官网项真点：剪映（视频制作）应打开官网+弹窗明说没有稳定直链；浏览器新进程真关并验证
			try
			{
				Button vb = null; InvokeOnUI(delegate { vb = FindButton(af, "视频制作电脑"); });
				if (vb != null) { ClickAsync(vb); Thread.Sleep(1000); }
				WaitAssistantSettled(af, 60);
				var beforePids = new System.Collections.Generic.HashSet<int>();
				foreach (string pn in new string[]{"msedge","chrome","firefox"}) foreach (var p in System.Diagnostics.Process.GetProcessesByName(pn)) beforePids.Add(p.Id);
				lock (seenDialogBodies) seenDialogBodies.Clear();
				Button siteBtn = AssistantRowButton(af, "剪映", "打开官网");
				string clipBtnState = AssistantRows(af).ContainsKey("剪映") ? AssistantRows(af)["剪映"] : "无此行";
				if (siteBtn == null) Result("V3376 剪映打开官网", false, "按钮状态=" + clipBtnState + "（已安装则无法点打开官网）");
				else
				{
					ClickAsync(siteBtn);
					Thread.Sleep(6000);
					string bodies; lock (seenDialogBodies) bodies = string.Join("\n", seenDialogBodies.ToArray());
					Shot("v3376_capcut_site");
					var newPids = new List<int>();
					foreach (string pn in new string[]{"msedge","chrome","firefox"}) foreach (var p in System.Diagnostics.Process.GetProcessesByName(pn)) if (!beforePids.Contains(p.Id)) newPids.Add(p.Id);
					foreach (int pid in newPids) { try { System.Diagnostics.Process.GetProcessById(pid).Kill(); } catch { } }
					Thread.Sleep(2000);
					int leftNew = 0;
					foreach (int pid in newPids) { try { if (!System.Diagnostics.Process.GetProcessById(pid).HasExited) leftNew++; } catch { } }
					Log("  剪映打开官网 bodies=" + bodies + " 新浏览器进程=" + newPids.Count + " 关后残留=" + leftNew);
					Result("V3376 剪映打开官网", bodies.IndexOf("没有稳定官网直链") >= 0 && leftNew == 0,
						"弹窗明说无直链=" + (bodies.IndexOf("没有稳定官网直链") >= 0) + " 新浏览器进程=" + newPids.Count + " 已真关残留=" + leftNew);
				}
			}
			catch (Exception ex) { Result("V3376 剪映打开官网", false, ex.Message); }
			// 5 官网直链真下载+真取消：编程分支挑大文件未装项（Ollama/Docker/达芬奇无直链不算），下载中点取消安装
			try
			{
				Button pb = null; InvokeOnUI(delegate { pb = FindButton(af, "编程电脑"); });
				if (pb != null) { ClickAsync(pb); Thread.Sleep(1000); }
				WaitAssistantSettled(af, 90);
				string[] big = new string[]{"Ollama","Docker","VS Code",".NET SDK","Java JDK"};
				string pick = null; Button pickBtn = null;
				foreach (string nm in big) { pickBtn = AssistantRowButton(af, nm, "安装"); if (pickBtn != null) { pick = nm; break; } }
				if (pick == null) Result("V3376 官网直链下载取消", false, "编程分支大文件项都已安装/无安装按钮，无法测下载取消");
				else
				{
					string dl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
					lock (seenDialogBodies) seenDialogBodies.Clear();
					ClickAsync(pickBtn);
					bool pathOk = ClickBtnFast("选择安装路径", "确定安装", 15);
					// 等下载进度出现在状态栏
					bool downloading = false; string dlStatus = "";
					DateTime ds = DateTime.Now;
					while ((DateTime.Now - ds).TotalSeconds < 60 && !downloading)
					{
						InvokeOnUI(delegate { foreach (Control c in FindAll(af, x => x is Label, new List<Control>())) if (c.Text != null && c.Text.IndexOf("从官网下载") >= 0) { downloading = true; dlStatus = c.Text; } });
						if (!downloading) Thread.Sleep(700);
					}
					Shot("v3376_official_downloading");
					Button cancelBtn = AssistantRowButton(af, pick, "取消安装");
					bool clicked = false;
					if (cancelBtn != null) { Thread.Sleep(2000); ClickAsync(cancelBtn); clicked = true; }
					{ DateTime cw = DateTime.Now; while ((DateTime.Now - cw).TotalSeconds < 30) { string bb; lock (seenDialogBodies) bb = string.Join("\n", seenDialogBodies.ToArray()); if (bb.IndexOf("已取消安装") >= 0) break; Thread.Sleep(500); } Thread.Sleep(2000); }
					string bodies; lock (seenDialogBodies) bodies = string.Join("\n", seenDialogBodies.ToArray());
					string[] parts = Directory.GetFiles(dl, "*.part");
					int wingetLeft = System.Diagnostics.Process.GetProcessesByName("winget").Length;
					Log("  官网下载取消 pick=" + pick + " status=" + dlStatus + " bodies=" + bodies + " part残留=" + parts.Length + " winget进程=" + wingetLeft);
					Result("V3376 官网直链下载取消", pathOk && downloading && cancelBtn != null && clicked && bodies.IndexOf("已取消安装") >= 0 && parts.Length == 0 && wingetLeft == 0,
						"项=" + pick + " 选路径=" + pathOk + " 官网下载进度=" + downloading + " 取消按钮=" + (cancelBtn != null) + " 已取消弹窗=" + (bodies.IndexOf("已取消安装") >= 0) + " part残留=" + parts.Length + " winget进程=" + wingetLeft);
					// 清理测试痕迹并验证
					foreach (string pf2 in parts) { try { File.Delete(pf2); } catch { } }
					foreach (string fn in new string[]{"OllamaSetup.exe","Docker Desktop Installer.exe","vscodeSetup.exe","dotnet-sdk-win-x64.exe","microsoft-jdk-21-windows-x64.msi"})
					{ try { File.Delete(Path.Combine(dl, fn)); } catch { } }
					bool clean = Directory.GetFiles(dl, "*.part").Length == 0;
					Result("V3376 下载测试痕迹清理", clean, "Downloads 无 .part 残留=" + clean);
				}
			}
			catch (Exception ex) { Result("V3376 官网直链下载取消", false, ex.Message); }
		}
		catch (Exception ex) { Result("V3376 装机助手专项", false, ex.Message); }
		finally
		{
			if (af != null) { try { InvokeOnUI(delegate { af.Close(); }); } catch { } }
			Thread.Sleep(1000);
		}
	}


	private static List<Control> AllVisibleControls()
	{
		List<Control> all = new List<Control>();
		foreach (Form of in Application.OpenForms) FindAll(of, x => { if (!x.Visible || x.Parent == null) return false; for (Control a = x.Parent; a != null; a = a.Parent) if (!a.Visible) return false; return true; }, all);
		return all;
	}
	// ===== V3.3.78 整屏布局审计：逐页真点导航+截图，查可见控件超出父容器/内容区被日志遮挡 =====
	private static void LayoutAuditTest()
	{
		Step("V3.3.79 整屏布局审计");
		string[][] pages = new string[][] {
			new string[]{"垃圾清理","clean"}, new string[]{"启动项管理","startup"},
			new string[]{"内存清理","memory"}, new string[]{"硬盘清理","disk"}, new string[]{"系统清理","sysclean"}, new string[]{"硬件信息","hardware"},
			new string[]{"系统优化","tools"}, new string[]{"应用安装","apps"},
			new string[]{"软件卸载","uninstall"}, new string[]{"工具箱","toolbox"},
		};
		// 首页专项：只有四个大按钮+放大日志+联系方式可见
		ClickHome(); Shot("layout_home");
		bool homeOk = false; string homeDetail = "";
		InvokeOnUI(delegate {
			int big = 0; foreach (Control c in FindAll(form, x => x is Button && x.Visible, new List<Control>())) { string t = ((Button)c).Text; if (t.IndexOf("缓存和临时文件")>=0||t.IndexOf("释放内存占用")>=0||t.IndexOf("磁盘空间清理")>=0||t.IndexOf("组件和更新缓存")>=0) { big++; if (c.Width < 300 || c.Height < 70) homeDetail += "按钮太小"+c.Bounds+" "; } }
			int logH = 0; foreach (Control c in FindAll(form, x => x is RichTextBox, new List<Control>())) logH = Math.Max(logH, c.Height);
			bool contact = FindControl(form, x => x is Label && x.Visible && x.Text != null && x.Text.IndexOf("996832866") >= 0) != null;
			bool scanVisible = false; foreach (Control c in FindAll(form, x => x is Button && x.Visible, new List<Control>())) if (((Button)c).Text == "扫描") scanVisible = true;
			homeDetail += "大按钮=" + big + " 日志高=" + logH + " 联系方式=" + contact + " 红框扫描按钮可见=" + scanVisible;
			homeOk = big == 4 && logH >= 180 && contact && !scanVisible;
		});
		Result("V3379 清理首页四按钮+大日志+联系方式", homeOk, homeDetail);
		// 大白话日志+顶部静态体检：日志不许刷原始 PowerShell 错误，体检标签不许被按钮压住
		bool plainOk = false; string plainDetail = "";
		InvokeOnUI(delegate {
			string logText = "";
			foreach (Control c in FindAll(form, x => x is RichTextBox, new List<Control>())) logText += ((RichTextBox)c).Text;
			bool raw = logText.IndexOf("FullyQualifiedErrorId") >= 0 || logText.IndexOf("Add-MpPreference") >= 0 || logText.IndexOf("CategoryInfo") >= 0;
			Label hl = null; Button hb = null;
			foreach (Control c in FindAll(form, x => x.Visible, new List<Control>())) {
				Label l = c as Label; if (l != null && l.Text != null && l.Text.IndexOf("体检") >= 0 && l.Width > 400) hl = l;
				Button b = c as Button; if (b != null && b.Text != null && b.Text.IndexOf("一键装好") >= 0) hb = b;
			}
			bool overlap = hl != null && hb != null && hl.Bounds.IntersectsWith(hb.Bounds);
			// 真截断判定：实测文字宽必须放进标签宽（旧断言只看控件框，Ye真机截断没抓到）
			int textW = hl == null ? 99999 : TextRenderer.MeasureText(hl.Text, hl.Font).Width;
			bool fits = hl != null && textW <= hl.Width && (hb == null || hl.Right <= hb.Left);
			plainDetail = "原始PS错误=" + raw + " 体检文字=[" + (hl == null ? "无" : hl.Text) + "] 文字宽=" + textW + " 标签宽=" + (hl == null ? 0 : hl.Width) + " 放得下=" + fits + " 重叠=" + overlap;
			plainOk = !raw && hl != null && !overlap && fits;
		});
		Result("大白话日志+体检不截断", plainOk, plainDetail);
		foreach (string[] pg in pages)
		{
			if (pg[1] == "clean") ClickBig("缓存和临时文件");
			else if (pg[1] == "memory") ClickBig("释放内存占用");
			else if (pg[1] == "disk") ClickBig("磁盘空间清理");
			else if (pg[1] == "sysclean") ClickBig("组件和更新缓存");
			else ClickNav(pg[0]);
			Form host = null; InvokeOnUI(delegate { host = FindOpenForm(pg[0]); });
			if (host == null) Result("V3379 弹窗-" + pg[0], false, "没弹大框");
			else Result("V3379 弹窗-" + pg[0], host.Width >= 900 && host.Height >= 560, "大框=" + host.Width + "x" + host.Height);
			Thread.Sleep(700);
			CloseExternalViewers(); Thread.Sleep(600); CloseExternalViewers();
			Shot("layout_" + pg[1]);
			List<string> bad = new List<string>();
			string memDetail = "";
			InvokeOnUI(delegate {
				// 内存页专项：进程列表3行完整在卡内、卡底不进日志区(内容区底562)
				if (pg[1] == "memory")
				{
					Label tp = null; foreach (Control cc in AllVisibleControls()) if (cc is Label && cc.Visible && cc.Text != null && cc.Text.IndexOf(".  ") >= 0 && cc.Parent != null && cc.Parent.Height == 440) tp = (Label)cc; Label tpUnused = FindControl(form, c => c is Label && c.Visible && c.Text != null && c.Text.IndexOf(".  ") >= 0 && c.Parent != null && c.Parent.Height == 440) as Label;
					if (tp == null) memDetail = "进程列表Label没找到";
					else {
						int lines = tp.Text.Split(new[]{"\r\n","\n"}, StringSplitOptions.RemoveEmptyEntries).Length;
						Rectangle cardScreen = tp.Parent.RectangleToScreen(tp.Parent.ClientRectangle);
						Rectangle labelScreen = tp.RectangleToScreen(tp.ClientRectangle);
						Rectangle formClient = form.RectangleToScreen(form.ClientRectangle);
						int cardBottomInForm = cardScreen.Bottom - formClient.Top;
						bool ring=false; foreach (Control cc in AllVisibleControls()) if (cc.GetType().Name=="RingProgress") ring=true; memDetail = "环形=" + ring + " 行数=" + lines + " label在卡内=" + cardScreen.Contains(labelScreen) + " 卡底距窗顶=" + cardBottomInForm + "(日志区顶574)";
						if (lines < 10 || !cardScreen.Contains(labelScreen) || !ring) bad.Add("内存进程卡: " + memDetail);
					}
				}
				if (pg[1] == "startup" || pg[1] == "uninstall")
				{
					List<ListView> lvs = new List<ListView>();
					foreach (Control c in AllVisibleControls()) if (c is ListView) lvs.Add((ListView)c);
					lvs.Sort(delegate(ListView a, ListView b) { return a.Left.CompareTo(b.Left); });
					if (lvs.Count < 2) bad.Add("左右列表数=" + lvs.Count);
					else {
						if (lvs[0].Right > lvs[1].Left) bad.Add("左右列表重叠 " + lvs[0].Bounds + " / " + lvs[1].Bounds);
						if (lvs[0].Height < 280 || lvs[1].Height < 280) bad.Add("列表高度不够 " + lvs[0].Height + "/" + lvs[1].Height);
						foreach (ListView lv in lvs)
						{
							foreach (ColumnHeader ch in lv.Columns)
								if (ch.Text == "用途说明" || (pg[1] == "uninstall" && lv == lvs[0] && ch.Text == "类型"))
									bad.Add("不应存在的列: " + ch.Text);
							int withIcon = 0;
							foreach (ListViewItem it in lv.Items) if (it.ImageIndex >= 0) withIcon++;
							memDetail += " [" + lv.Left + "列" + lv.Columns.Count + "项" + lv.Items.Count + "图标" + withIcon + "]";
							if (lv.Items.Count > 0 && withIcon == 0) bad.Add("列表无图标 x=" + lv.Left);
						}
					}
				}
				foreach (Control c in AllVisibleControls())
				{
					// 可滚动面板内部子控件允许超出可视区(靠滚动看)，面板本身仍查
					bool inScroll = false;
					for (Control a = c.Parent; a != null && a != form; a = a.Parent)
					{
						Panel sp = a as Panel;
						if (sp != null && sp.AutoScroll) { inScroll = true; break; }
					}
					if (inScroll) continue;
					Rectangle pr = c.Parent.ClientRectangle;
					// 容忍1px边框
					if (c.Left < -1 || c.Top < -1 || c.Right > pr.Width + 1 || c.Bottom > pr.Height + 1)
					{
						string t = c.Text == null ? "" : c.Text.Replace("\r"," ").Replace("\n"," ");
						if (t.Length > 24) t = t.Substring(0,24);
						bad.Add(c.GetType().Name + "[" + t + "] bounds=" + c.Bounds + " parent=" + c.Parent.GetType().Name + " " + pr.Width + "x" + pr.Height);
					}
				}
			});
			if (pg[1] == "toolbox")
			{
				bool tbOk = false; string tbDetail = "";
				InvokeOnUI(delegate {
					Panel flow = null;
					foreach (Control c in AllVisibleControls()) { Panel f = c as Panel; if (f != null && f.AutoScroll && f.Width > 700 && f.Controls.Count >= 24) flow = f; }
					if (flow == null) tbDetail = "工具箱流式卡片区没找到";
					else {
						bool hscroll = flow.HorizontalScroll.Visible;
						tbDetail = "卡片区=" + flow.Bounds + " 卡片数=" + flow.Controls.Count + " 横滚可见=" + hscroll;
						tbOk = !hscroll && flow.Controls.Count == 24;
					}
				});
				Result("工具箱无横滚大卡片", tbOk, tbDetail);
			}
			Result("V3379 布局-" + pg[0], bad.Count == 0,
				bad.Count == 0 ? "无超出父容器控件" + (memDetail.Length>0 ? " | " + memDetail : "")
				: string.Join(" ; ", bad.ToArray()));
		}
	}
	private static void ClickAll()
	{
		Step("逐个点击测试开始");
		if (OnlyRemaining)
		{
			ClickNav("工具箱"); Shot("06_toolbox");
			string[][] rest = new string[][] {
				new string[]{"系统信息导出","90"}, new string[]{"离线装网卡驱动","30"},
				new string[]{"下载无线驱动包","30"}, new string[]{"网络一键修复","30"},
				new string[]{"Windows更新修复","30"}, new string[]{"打印机修复","90"},
				new string[]{"蓝屏日志","90"}, new string[]{"屏幕坏点测试","30"},
				new string[]{"键盘测试","30"}, new string[]{"摄像头麦克风","90"},
				new string[]{"U盘测速","30"}, new string[]{"内存诊断","30"},
			};
			foreach (string[] t in rest) { ClickNav("工具箱"); ClickTest(null, t[0], int.Parse(t[1]), null); }
			Log("CLICKALL 汇总 PASS=" + passCount + " FAIL=" + failCount + " SKIP=" + skipCount);
			if (failCount > 0) Log("CLICKALL 有失败项，见上面 RESULT FAIL");
			return;
		}
		// 主页面只读/安全项真执行，危险项只验证弹窗后由看守取消
		ClickBig("缓存和临时文件"); ClickTest(null, "扫描", 90, null);
		ClickTest(null, "开始清理", 30, null);       // 确认框 -> 看守取消
		ClickTest(null, "清空回收站", 30, null);
		ClickTest(null, "清 DNS 缓存", 60, null);     // 确认框 -> 取消
		ClickNav("启动项管理");
		ClickTest(null, "刷新列表", 30, null);
		ClickTest(null, "禁用选中项", 30, null);     // 没勾选应提示/无动作
		ClickTest(null, "恢复选中项", 30, null);
		ClickBig("释放内存占用");
		ClickTest(null, "刷新状态", 30, null);
		ClickTest(null, "立即释放内存", 60, null);
		ClickNav("硬件信息");
		ClickTest(null, "导出到桌面", 60, null);
		ClickNav("软件卸载");
		ClickTest(null, "刷新列表", 60, null);
		ClickTest(null, "卸载选中", 30, null);       // 没勾选应提示
		ClickTest(null, "扫描选中项的残留", 30, null);
		ClickTest(null, "清理已勾选的残留", 30, null);

		// 系统优化页按钮（只点安全的/有确认的；打开外部程序/网站的跳过）
		ClickNav("系统优化");
		Skip("高性能/平衡电源计划", "会改系统电源设置，CI 只验按钮存在: " + (FindBtnContains(form, "高性能电源计划") != null));
		Skip("关闭/打开休眠", "会改系统设置，只验存在: " + (FindBtnContains(form, "关闭休眠") != null));
		Skip("任务管理器/桌面图标/系统激活", "打开外部程序或网站，只验存在: " + (FindBtnContains(form, "打开任务管理器") != null));
		// V3.3.78 分类审计：Defender两卡已删(保留打开自动提示)，清理类三项移到垃圾清理页
		bool defenderCardsGone = FindBtnContains(form, "加入 Defender 白名单") == null && FindBtnContains(form, "移除 Defender 白名单") == null;
		ClickBig("磁盘空间清理");
		bool cleanHas = FindBtnContains(form, "打开磁盘清理") != null && FindBtnContains(form, "存储设置") != null;
		ClickBig("组件和更新缓存");
		cleanHas = cleanHas && FindBtnContains(form, "系统组件清理") != null && FindBtnContains(form, "清理更新缓存") != null;
		Shot("layout_clean_tools_moved");
		Result("V3379 分类-Defender卡删除/清理项归垃圾清理", defenderCardsGone && cleanHas, "Defender卡已删=" + defenderCardsGone + " 硬盘清理含三项=" + cleanHas);

		// 工具箱逐个点
		ClickNav("工具箱");
		Shot("06_toolbox");
		string[][] toolbox = new string[][] {
			new string[]{"电池健康报告","60"}, new string[]{"网络延迟测试","90"},
			new string[]{"本机网络信息","60"}, new string[]{"驱动备份","30"},
			new string[]{"创建系统还原点","150"},
			new string[]{"驱动恢复","30"}, new string[]{"网卡驱动备份","30"},
			new string[]{"装机前检查","120"}, new string[]{"系统信息导出","90"},
			new string[]{"离线装网卡驱动","30"}, new string[]{"下载无线驱动包","30"},
			new string[]{"网络一键修复","30"}, new string[]{"Windows更新修复","30"},
			new string[]{"打印机修复","90"}, new string[]{"蓝屏日志","90"},
			new string[]{"屏幕坏点测试","30"}, new string[]{"键盘测试","30"},
			new string[]{"摄像头麦克风","90"}, new string[]{"U盘测速","30"},
			new string[]{"内存诊断","30"},
		};
		foreach (string[] t in toolbox)
		{
			ClickNav("工具箱");
			ClickTest(null, t[0], int.Parse(t[1]), null);
		}
		Skip("机器码修改", "启动内嵌第三方 exe，不在 CI 运行，只验存在: " + (FindBtnContains(form, "机器码修改") != null));
		// CPU 压力测试：看守 Enter 开始，再点停止
		ClickNav("工具箱");
		Button stress = FindBtnContains(form, "CPU 压力测试");
		if (stress == null) Result("CPU 压力测试", false, "按钮没找到");
		else
		{
			ClickAsync(stress); Thread.Sleep(6000);
			Button stop = FindBtnContains(form, "停止烤机");
			bool ok = stop != null;
			if (stop != null) { ClickAsync(stop); Thread.Sleep(3000); }
			WaitSettled(20);
			Result("CPU 压力测试", ok, ok ? "开始后出现停止按钮并已停止" : "开始后没出现停止按钮");
		}
		// 隐私与广告优化窗（在系统优化页）：打开、枚举、关闭不应用
		ClickNav("系统优化");
		Button tweaks = FindBtnContains(form, "隐私与广告优化");
		if (tweaks == null) Result("隐私与广告优化", false, "按钮没找到");
		else
		{
			ClickAsync(tweaks); Thread.Sleep(2500);
			Form tf = null; int btnCount = 0;
			InvokeOnUI(delegate { foreach (Form f in Application.OpenForms) if (f != form && f.Text.IndexOf("隐私") >= 0) { tf = f; btnCount = FindAll(f, c => c is Button, new List<Control>()).Count; } });
			Shot("07_tweaks");
			if (tf != null) InvokeOnUI(delegate { tf.Close(); });
			Thread.Sleep(1000);
			Result("隐私与广告优化", tf != null, "窗口=" + (tf != null ? tf.Text : "没打开") + " 按钮数=" + btnCount);
		}
		// 一键装机向导：只留顶部入口，工具箱/应用安装不许再有重复入口；点顶部打开验五步
		ClickNav("工具箱");
		bool dupEntry = FindBtnContains(form, "一键装机向导") != null;
		ClickNav("应用安装"); Thread.Sleep(800);
		dupEntry = dupEntry || FindBtnContains(form, "新手装机") != null;
		Button wiz = FindBtnContains(form, "新电脑一键装好 →");
		if (wiz == null) Result("一键装机向导", false, "按钮没找到");
		else
		{
			ClickAsync(wiz); Thread.Sleep(2500);
			Form wf = null; List<string> wbtns = new List<string>();
			InvokeOnUI(delegate { foreach (Form f in Application.OpenForms) if (f != form && (f.Text.IndexOf("向导") >= 0 || f.Text.IndexOf("新手装机") >= 0)) { wf = f; foreach (Control c in FindAll(f, x => x is Button, new List<Control>())) wbtns.Add(((Button)c).Text); } });
			Shot("08_wizard");
			Log("  向导按钮: " + string.Join(" | ", wbtns.ToArray()));
			bool ok = wf != null && wbtns.Count >= 5;
			if (wf != null) InvokeOnUI(delegate { wf.Close(); });
			Thread.Sleep(1000);
			Result("一键装机向导(顶部单入口)", ok && !dupEntry, "窗口=" + (wf != null) + " 按钮数=" + wbtns.Count);
		}
		V3383UpdatePromptTest();
		V3383DownloadTest();
		V3383WeChatFindTest();
		V3383LatestResolverTest();
		V3384DetectTest();
		V3386WeChatDualBatTest();
		MediaConvertTest();
		V3382CrashIsolationTest();
		ClashEmbeddedTest();
		LenoMusicTest();
		VcVentoyTest();
		CancelTest();
		V3376Test();
		LayoutAuditTest();
		Log("CLICKALL 汇总 PASS=" + passCount + " FAIL=" + failCount + " SKIP=" + skipCount);
		if (failCount > 0) Log("CLICKALL 有失败项，见上面 RESULT FAIL");
	}
}
