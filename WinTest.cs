using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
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
	// 主窗句柄（Shown 里在 UI 线程上抓一次）。看守线程关弹窗只认这个句柄，绝不碰主窗。
	private static IntPtr mainHwnd = IntPtr.Zero;

	[STAThread]
	private static void Main()
	{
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
		Thread.Sleep(14 * 60 * 1000);
		if (!done)
		{
			Log("WATCHDOG: 14 分钟未跑完，强制退出（最后一步=" + step + "）");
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

	private static void Watcher()
	{
		// 2026-12-09 #5 教训：盲按 Alt+F4 会误关主窗口（01:27:45 那次直接把进程杀了，W5–W8 全没跑，
		// 还因为退出码 0 让工作流报了假绿灯）。现在改成：只对弹窗自己的句柄发 WM_CLOSE，绝不向
		// 前台窗口盲发按键；主窗句柄和硬件信息弹窗一律不动。
		// 另外：开头的两次盲按 Enter 已去掉，Defender 框改由下面循环按标题识别后按 Enter。
		string lastDlg = "";
		DateTime dlgSince = DateTime.Now;
		while (!done)
		{
			Thread.Sleep(1000);
			try
			{
				string title = ForegroundTitle();
				bool isMain = title == "" || title.IndexOf("电脑工具包") >= 0;
				if (isMain) { lastDlg = ""; continue; }
				// 硬件信息弹窗是驱动主动打开、要检查的对象，看守绝不碰，驱动自己在 W6 关掉它
				if (title.IndexOf("硬件信息") >= 0) { lastDlg = ""; continue; }
				// ShowBusy 进度窗：有 ProgressBar 的模态窗是正在跑的任务，绝不关，等它自己跑完弹结果框
				bool isBusy = false;
				try { foreach (Form of in Application.OpenForms) { if (of != null && of.Text == title && FindControl(of, c => c is ProgressBar) != null) { isBusy = true; break; } } } catch { }
				if (isBusy) { lastDlg = ""; continue; }
				// 一键装机向导/系统优化/键盘测试：驱动自己操作关闭，看守不碰
				if (title.IndexOf("一键装机向导") >= 0 || title.IndexOf("键盘测试") >= 0) { lastDlg = ""; continue; }
				if (title != lastDlg) { lastDlg = title; dlgSince = DateTime.Now; Shot("dlg_" + Sanitize(title)); }
				// Defender 白名单是 MessageBox（Yes/No 或 OK）：Esc 关不掉 Yes/No，必须按 Enter。
				// Enter = 默认按钮：Yes/No 框选“是”（同意加白名单），随后弹出的 OK 提示框再按一次 Enter 关掉。
				// 注意：安装路径对话框是自定义窗体、标题“选择安装路径”，不走这条，仍用下面的 Esc 逻辑，
				// 否则 Enter 会按到“确定安装”真的开始装。
				if (title.IndexOf("Defender") >= 0 || title.IndexOf("白名单") >= 0)
				{
					Log("  看守：Defender 提示框 \"" + title + "\"，按 Enter");
					try { SendKeys.SendWait("{ENTER}"); } catch { }
					Thread.Sleep(1500);
					lastDlg = "";
					continue;
				}
				// “CPU 压力测试”是 Yes/No 的 MessageBox：Esc 关不掉，WM_CLOSE 在这台 runner 上发了 30 次
				// 也没关掉（#9 日志 02:02–02:05 实证，句柄一直是 67136）。但 Enter 能关 MessageBox
				// （Defender 框就是这么关的），默认按钮是“是”，正好是 W6 要的：点“是”开始烤机，
				// 驱动才能继续检查按钮变红、再点“停止烤机”。烤机只跑几秒就被驱动停掉，不会跑满 10 分钟。
				if (title.IndexOf("CPU 压力测试") >= 0)
				{
					Log("  看守：CPU 压力测试确认框，按 Enter（选“是”，开始烤机）");
					try { SendKeys.SendWait("{ENTER}"); } catch { }
					Thread.Sleep(1500);
					lastDlg = "";
					continue;
				}
				// 弹窗停留超过 6 秒就关掉：先 Esc（带取消按钮的窗体，如路径对话框），不行再按句柄发 WM_CLOSE
				if ((DateTime.Now - dlgSince).TotalSeconds > 6)
				{
					Log("  看守：弹窗 \"" + title + "\" 超时，Esc 关掉");
					try { SendKeys.SendWait("{ESC}"); } catch { }
					Thread.Sleep(1500);
					if (ForegroundTitle() == title)
					{
						// Esc 没关掉：优先用 Application.OpenForms 按标题找窗体（托管，标题是真中文，
						// 不受 Win32 ANSI 影响；#7 就是 FindWindow 按乱码标题找不到窗才卡死在 W4）。
						// 找不到（比如 MessageBox 不在 OpenForms 里）再用 FindWindow（Unicode）兜底。
						// 只关这个弹窗，句柄是主窗就跳过，绝不向“当前前台窗口”盲发 Alt+F4。
						// 诊断行把每个判断值都写出来，再失败直接看日志就知道是哪一步，不用猜。
						Form target = null;
						try
						{
							foreach (Form of in Application.OpenForms)
							{
								if (of != null && of.Text == title) { target = of; break; }
							}
						}
						catch (Exception ex) { Log("  看守：枚举 OpenForms 失败: " + ex.Message); }
						IntPtr hTarget = IntPtr.Zero;
						string how = "";
						if (target != null)
						{
							try { hTarget = target.Handle; how = "OpenForms"; } catch { }
						}
						if (hTarget == IntPtr.Zero)
						{
							try { hTarget = FindWindow(null, title); how = "FindWindow"; } catch { }
						}
						IntPtr fgNow = GetForegroundWindow();
						Log("  看守：Esc 没关掉，关弹窗诊断：标题=\"" + title + "\"，来源=" + how + "，句柄=" + hTarget + "，主窗句柄=" + mainHwnd + "，前台句柄=" + fgNow + "，前台标题=\"" + ForegroundTitle() + "\"");
						if (hTarget != IntPtr.Zero && hTarget != mainHwnd)
						{
							Log("  看守：按句柄发 WM_CLOSE（句柄=" + hTarget + "）");
							try { PostMessage(hTarget, WM_CLOSE, IntPtr.Zero, IntPtr.Zero); } catch { }
						}
						else
						{
							Log("  看守：句柄无效或是主窗，不关（防误杀）");
						}
					}
					lastDlg = "";
				}
			}
			catch (Exception ex) { Log("  看守异常: " + ex.Message); }
		}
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
				List<Control> installBtns = FindAll(form, c => c is Button && ((Button)c).Text == "一键安装", new List<Control>());
				List<Control> siteBtns = FindAll(form, c => c is Button && ((Button)c).Text == "官网", new List<Control>());
				List<Control> tutBtns = FindAll(form, c => c is Button && ((Button)c).Text == "教程", new List<Control>());
				Log("  一键安装按钮数: " + installBtns.Count + "，官网按钮数: " + siteBtns.Count + "，教程按钮数: " + tutBtns.Count);
			});

			Step("W3 点一键安装（微信），等路径对话框");
			InvokeOnUI(delegate
			{
				Button b = FindButton(form, "一键安装");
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
				Button b = FindButton(form, "读取硬件信息");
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
				Button b = FindButton(form, "读取硬件信息");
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
			string[] pages = { "  垃圾清理", "  启动项管理", "  内存优化", "  硬件信息", "  系统工具", "  应用安装", "  软件卸载", "  工具箱" };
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
		foreach (Form f in Application.OpenForms)
			if (f.Text != null && f.Text.IndexOf(titlePart, StringComparison.OrdinalIgnoreCase) >= 0) return f;
		return null;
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
		InvokeOnUI(delegate { found = FindControl(parent, c => c is Button && ((Button)c).Text != null && ((Button)c).Text.IndexOf(part) >= 0) as Button; });
		return found;
	}
	private static string AllText()
	{
		string t = "";
		try { InvokeOnUI(delegate {
			foreach (Control c in FindAll(form, x => x is TextBoxBase, new List<Control>())) t += ((TextBoxBase)c).Text + "\n";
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
			string title = ForegroundTitle();
			if (title != "" && title.IndexOf("电脑工具包") < 0) seen.Add(title);
			int openForms = 0;
			try { InvokeOnUI(delegate { openForms = Application.OpenForms.Count; }); } catch { }
			bool mainFg = title == "" || title.IndexOf("电脑工具包") >= 0;
			if (mainFg && openForms <= 1) { quiet++; if (quiet >= 2) break; }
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
	// 点一个按钮并判定：找到+点击后在超时内回到主窗 = PASS；expectText 非空时还要求日志/结果框出现该文本
	private static void ClickTest(string page, string btnPart, int timeoutSec, string expectText)
	{
		if (page != null) ClickNav(page);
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
		Shot("click_" + Sanitize(btnPart));
		Result(btnPart, ok, detail);
	}

	private static void ClickAll()
	{
		Step("逐个点击测试开始");
		// 主页面只读/安全项真执行，危险项只验证弹窗后由看守取消
		ClickTest("垃圾清理", "扫描", 90, null);
		ClickTest(null, "开始清理", 30, null);       // 确认框 -> 看守取消
		ClickTest(null, "清空回收站", 30, null);     // 确认框 -> 取消
		ClickNav("启动项管理");
		ClickTest(null, "刷新列表", 30, null);
		ClickTest(null, "禁用选中项", 30, null);     // 没勾选应提示/无动作
		ClickTest(null, "恢复选中项", 30, null);
		ClickNav("内存优化");
		ClickTest(null, "刷新状态", 30, null);
		ClickTest(null, "立即释放内存", 60, null);
		ClickNav("硬件信息");
		ClickTest(null, "导出到桌面", 60, null);
		ClickNav("软件卸载");
		ClickTest(null, "刷新列表", 60, null);
		ClickTest(null, "卸载选中", 30, null);       // 没勾选应提示
		ClickTest(null, "扫描选中项的残留", 30, null);
		ClickTest(null, "清理已勾选的残留", 30, null);

		// 系统工具页按钮（只点安全的/有确认的；打开外部程序/网站的跳过）
		ClickNav("系统工具");
		Skip("高性能/平衡电源计划", "会改系统电源设置，CI 只验按钮存在: " + (FindBtnContains(form, "高性能电源计划") != null));
		Skip("关闭/打开休眠", "会改系统设置，只验存在: " + (FindBtnContains(form, "关闭休眠") != null));
		Skip("系统组件清理/打开磁盘清理/任务管理器/存储设置/桌面图标/系统激活", "打开外部程序或网站，只验存在: " + (FindBtnContains(form, "系统组件清理") != null) + "/" + (FindBtnContains(form, "打开任务管理器") != null));
		Skip("加入/移除 Defender 白名单", "会改 Defender 排除项，只验存在: " + (FindBtnContains(form, "加入 Defender 白名单") != null));

		// 工具箱逐个点
		ClickNav("工具箱");
		Shot("06_toolbox");
		string[][] toolbox = new string[][] {
			new string[]{"电池健康报告","60"}, new string[]{"网络延迟测试","90"},
			new string[]{"本机网络信息","60"}, new string[]{"驱动备份","30"},
			new string[]{"清 DNS 缓存","60"}, new string[]{"创建系统还原点","150"},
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
		// 系统优化窗：打开、枚举、关闭不应用
		ClickNav("工具箱");
		Button tweaks = FindBtnContains(form, "系统优化");
		if (tweaks == null) Result("系统优化", false, "按钮没找到");
		else
		{
			ClickAsync(tweaks); Thread.Sleep(2500);
			Form tf = null; int btnCount = 0;
			InvokeOnUI(delegate { foreach (Form f in Application.OpenForms) if (f != form) { tf = f; btnCount = FindAll(f, c => c is Button, new List<Control>()).Count; } });
			Shot("07_tweaks");
			if (tf != null) InvokeOnUI(delegate { tf.Close(); });
			Thread.Sleep(1000);
			Result("系统优化", tf != null, "窗口=" + (tf != null ? tf.Text : "没打开") + " 按钮数=" + btnCount);
		}
		// 一键装机向导：打开、验五步按钮、点第5步系统优化再关、关向导（不真装软件）
		ClickNav("工具箱");
		Button wiz = FindBtnContains(form, "一键装机向导");
		if (wiz == null) Result("一键装机向导", false, "按钮没找到");
		else
		{
			ClickAsync(wiz); Thread.Sleep(2500);
			Form wf = null; List<string> wbtns = new List<string>();
			InvokeOnUI(delegate { foreach (Form f in Application.OpenForms) if (f != form && f.Text.IndexOf("向导") >= 0) { wf = f; foreach (Control c in FindAll(f, x => x is Button, new List<Control>())) wbtns.Add(((Button)c).Text); } });
			Shot("08_wizard");
			Log("  向导按钮: " + string.Join(" | ", wbtns.ToArray()));
			bool ok = wf != null && wbtns.Count >= 5;
			if (wf != null) InvokeOnUI(delegate { wf.Close(); });
			Thread.Sleep(1000);
			Result("一键装机向导", ok, "窗口=" + (wf != null) + " 按钮数=" + wbtns.Count);
		}
		Log("CLICKALL 汇总 PASS=" + passCount + " FAIL=" + failCount + " SKIP=" + skipCount);
		if (failCount > 0) Log("CLICKALL 有失败项，见上面 RESULT FAIL");
	}
}
