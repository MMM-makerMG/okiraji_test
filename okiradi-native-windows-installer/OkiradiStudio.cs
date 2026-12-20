using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using System.Xml;

[assembly: System.Reflection.AssemblyTitle("オキラジ録音スタジオ")]
[assembly: System.Reflection.AssemblyDescription("FM 85.4MHz オキラジ ライブ聴取・MP3録音・予約録音")]
[assembly: System.Reflection.AssemblyProduct("オキラジ録音スタジオ")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

namespace OkiradiStudio
{
    public class RecordingEntry
    {
        public string Title { get; set; }
        public string FilePath { get; set; }
        public string RecordedAt { get; set; }
        public int Bitrate { get; set; }
    }

    public class ProgramSlot
    {
        public int DayOfWeek { get; set; }
        public string StartTime { get; set; }
        public string EndTime { get; set; }
        public int DurationMin { get; set; }
        public string Title { get; set; }
        public string Description { get; set; }
    }

    public class AppConfig
    {
        public string SaveDir { get; set; }
        public int Bitrate { get; set; }
        public int Volume { get; set; }
        public bool ScheduleEnabled { get; set; }
        public string ScheduleTitle { get; set; }
        public string ScheduleTime { get; set; }
        public int ScheduleDurationMin { get; set; }
        public bool ScheduleDaily { get; set; }
        public string ScheduleLastRunKey { get; set; }
    }

    internal static class NetConstants
    {
        public const string StationId = "okiradi";
        public const string StationName = "オキラジ";
        public const string StationFreq = "FM 85.4MHz";
        public const string FmplaplaOrigin = "https://fmplapla.com";
        public const string SelectStreamUrl = "https://fmplapla.com/api/select_stream?station=okiradi&burst=5";
        public const string WsSubprotocol = "listener.fmplapla.com";
        public const string ListenRadioChannelId = "30066";
        public const string ListenRadioScheduleUrl = "https://listenradio.jp/service/schedule.aspx?channelid=30066";
    }

    internal static class ToolLocator
    {
        public static string FindExecutable(string baseName)
        {
            string exeName = baseName + ".exe";
            string appDir = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates = new string[]
            {
                Path.Combine(appDir, exeName),
                Path.Combine(appDir, "bin", exeName),
                Path.Combine(@"C:\ffmpeg\bin", exeName)
            };

            int i;
            for (i = 0; i < candidates.Length; i++)
            {
                if (File.Exists(candidates[i]))
                {
                    return candidates[i];
                }
            }

            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            string[] parts = pathEnv.Split(';');
            for (i = 0; i < parts.Length; i++)
            {
                string dir = parts[i].Trim();
                if (dir.Length == 0) continue;
                try
                {
                    string candidate = Path.Combine(dir, exeName);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch { }
            }
            return null;
        }
    }

    internal static class FileSafety
    {
        public static string SanitizeFilename(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return "okiradi";
            string cleaned = Regex.Replace(input, @"[\\/:*?""<>|\r\n\t]+", "_").Trim();
            cleaned = cleaned.Trim('.', ' ');
            if (cleaned.Length > 72) cleaned = cleaned.Substring(0, 72);
            return cleaned.Length > 0 ? cleaned : "okiradi";
        }
    }

    internal class StreamTicket
    {
        public string Location { get; set; }
        public string Token { get; set; }
    }

    internal static class FmplaplaClient
    {
        public static StreamTicket FetchTicket()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(NetConstants.SelectStreamUrl);
            req.Method = "POST";
            req.ContentLength = 0;
            req.Timeout = 12000;
            req.ReadWriteTimeout = 12000;
            req.UserAgent = "OkiradiDesktopStudio/1.0";
            req.Referer = NetConstants.FmplaplaOrigin + "/" + NetConstants.StationId;
            req.Headers.Add("Origin", NetConstants.FmplaplaOrigin);

            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (Stream stream = resp.GetResponseStream())
            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
            {
                string json = reader.ReadToEnd();
                JavaScriptSerializer ser = new JavaScriptSerializer();
                Dictionary<string, object> dict = ser.Deserialize<Dictionary<string, object>>(json);
                if (dict == null || !dict.ContainsKey("location") || !dict.ContainsKey("token"))
                {
                    throw new InvalidOperationException("FMプラプラから接続情報を取得できませんでした。");
                }
                string location = Convert.ToString(dict["location"]);
                string token = Convert.ToString(dict["token"]);

                Uri uri;
                if (!Uri.TryCreate(location, UriKind.Absolute, out uri) || uri.Scheme != "wss")
                {
                    throw new InvalidOperationException("不正な接続URLが返されました。");
                }
                string host = uri.Host.ToLowerInvariant();
                if (host != "fmplapla.com" && !host.EndsWith(".fmplapla.com"))
                {
                    throw new InvalidOperationException("許可されていない配信ホストです。");
                }

                StreamTicket ticket = new StreamTicket();
                ticket.Location = uri.ToString();
                ticket.Token = token;
                return ticket;
            }
        }

        public static void RunPipeLoop(
            Process targetProc,
            CancellationToken token,
            Action<string> onError,
            Action onFinished)
        {
            Task.Run(async () =>
            {
                int retryMs = 800;
                while (!token.IsCancellationRequested)
                {
                    if (targetProc == null || targetProc.HasExited) break;
                    ClientWebSocket ws = null;
                    try
                    {
                        StreamTicket ticket = FetchTicket();
                        ws = new ClientWebSocket();
                        ws.Options.AddSubProtocol(NetConstants.WsSubprotocol);
                        ws.Options.SetRequestHeader("Origin", NetConstants.FmplaplaOrigin);
                        await ws.ConnectAsync(new Uri(ticket.Location), token);

                        byte[] tokenBytes = Encoding.UTF8.GetBytes(ticket.Token);
                        await ws.SendAsync(new ArraySegment<byte>(tokenBytes), WebSocketMessageType.Text, true, token);
                        retryMs = 800;

                        byte[] buffer = new byte[16384];
                        while (ws.State == WebSocketState.Open && !token.IsCancellationRequested)
                        {
                            if (targetProc.HasExited) break;
                            WebSocketReceiveResult result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), token);
                            if (result.MessageType == WebSocketMessageType.Close) break;
                            if (result.MessageType == WebSocketMessageType.Binary && result.Count > 0)
                            {
                                Stream stdin = targetProc.StandardInput.BaseStream;
                                stdin.Write(buffer, 0, result.Count);
                                stdin.Flush();
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (!token.IsCancellationRequested && onError != null)
                        {
                            onError(ex.Message);
                        }
                        try
                        {
                            await Task.Delay(retryMs, token);
                        }
                        catch { break; }
                        retryMs = Math.Min((int)(retryMs * 1.5), 5000);
                    }
                    finally
                    {
                        if (ws != null)
                        {
                            try { ws.Dispose(); } catch { }
                        }
                    }
                }

                try
                {
                    if (targetProc != null && !targetProc.HasExited)
                    {
                        targetProc.StandardInput.Close();
                    }
                }
                catch { }

                if (onFinished != null) onFinished();
            });
        }
    }

    internal static class ListenRadioClient
    {
        private static int ParseDay(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return -1;
            string s = raw.Trim();
            int num;
            if (int.TryParse(s, out num) && num >= 0 && num <= 6) return num;
            if (s.IndexOf("日") >= 0 || s.IndexOf("sun", StringComparison.OrdinalIgnoreCase) >= 0) return 0;
            if (s.IndexOf("月") >= 0 || s.IndexOf("mon", StringComparison.OrdinalIgnoreCase) >= 0) return 1;
            if (s.IndexOf("火") >= 0 || s.IndexOf("tue", StringComparison.OrdinalIgnoreCase) >= 0) return 2;
            if (s.IndexOf("水") >= 0 || s.IndexOf("wed", StringComparison.OrdinalIgnoreCase) >= 0) return 3;
            if (s.IndexOf("木") >= 0 || s.IndexOf("thu", StringComparison.OrdinalIgnoreCase) >= 0) return 4;
            if (s.IndexOf("金") >= 0 || s.IndexOf("fri", StringComparison.OrdinalIgnoreCase) >= 0) return 5;
            if (s.IndexOf("土") >= 0 || s.IndexOf("sat", StringComparison.OrdinalIgnoreCase) >= 0) return 6;
            return -1;
        }

        private static string NormalizeTime(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            Match m = Regex.Match(raw, @"(\d{1,2}):(\d{2})");
            if (!m.Success) return null;
            int h = int.Parse(m.Groups[1].Value) % 24;
            int min = int.Parse(m.Groups[2].Value);
            return h.ToString("00") + ":" + min.ToString("00");
        }

        private static int CalcDuration(string start, string end)
        {
            try
            {
                string[] sp = start.Split(':');
                string[] ep = end.Split(':');
                int sMin = int.Parse(sp[0]) * 60 + int.Parse(sp[1]);
                int eMin = int.Parse(ep[0]) * 60 + int.Parse(ep[1]);
                int diff = eMin - sMin;
                if (diff <= 0) diff += 1440;
                if (diff < 1) diff = 1;
                if (diff > 720) diff = 720;
                return diff;
            }
            catch { return 60; }
        }

        public static List<ProgramSlot> FetchSchedule(out string sourceLabel, out string notice)
        {
            List<ProgramSlot> list = new List<ProgramSlot>();
            notice = null;
            try
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(NetConstants.ListenRadioScheduleUrl);
                req.Method = "GET";
                req.Timeout = 10000;
                req.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";
                req.Referer = "https://listenradio.jp/";

                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream st = resp.GetResponseStream())
                using (StreamReader sr = new StreamReader(st, Encoding.UTF8))
                {
                    string body = sr.ReadToEnd().Trim();
                    if (body.StartsWith("{") || body.StartsWith("["))
                    {
                        JavaScriptSerializer ser = new JavaScriptSerializer();
                        object parsed = ser.DeserializeObject(body);
                        Array arr = parsed as Array;
                        if (arr == null)
                        {
                            Dictionary<string, object> root = parsed as Dictionary<string, object>;
                            if (root != null)
                            {
                                if (root.ContainsKey("ChannelProgram")) arr = root["ChannelProgram"] as Array;
                                else if (root.ContainsKey("Schedule")) arr = root["Schedule"] as Array;
                                else if (root.ContainsKey("programs")) arr = root["programs"] as Array;
                            }
                        }
                        if (arr != null)
                        {
                            foreach (object item in arr)
                            {
                                Dictionary<string, object> o = item as Dictionary<string, object>;
                                if (o == null) continue;
                                string title = GetString(o, "ProgramName", "title", "name");
                                string stTime = NormalizeTime(GetString(o, "StartTime", "startTime", "start"));
                                string edTime = NormalizeTime(GetString(o, "EndTime", "endTime", "end"));
                                int day = ParseDay(GetString(o, "Week", "DayOfWeek", "day"));
                                if (!string.IsNullOrEmpty(title) && stTime != null && edTime != null && day >= 0)
                                {
                                    ProgramSlot slot = new ProgramSlot();
                                    slot.DayOfWeek = day;
                                    slot.StartTime = stTime;
                                    slot.EndTime = edTime;
                                    slot.DurationMin = CalcDuration(stTime, edTime);
                                    slot.Title = title;
                                    slot.Description = GetString(o, "Detail", "Summary", "description");
                                    list.Add(slot);
                                }
                            }
                        }
                    }
                    else if (body.Contains("<"))
                    {
                        XmlDocument doc = new XmlDocument();
                        doc.LoadXml(body);
                        XmlNodeList nodes = doc.SelectNodes("//ChannelProgram | //Program | //Item");
                        if (nodes != null)
                        {
                            foreach (XmlNode n in nodes)
                            {
                                string title = GetXmlText(n, "ProgramName", "Title", "Name");
                                string stTime = NormalizeTime(GetXmlText(n, "StartTime", "Start"));
                                string edTime = NormalizeTime(GetXmlText(n, "EndTime", "End"));
                                int day = ParseDay(GetXmlText(n, "Week", "DayOfWeek", "Day"));
                                if (!string.IsNullOrEmpty(title) && stTime != null && edTime != null && day >= 0)
                                {
                                    ProgramSlot slot = new ProgramSlot();
                                    slot.DayOfWeek = day;
                                    slot.StartTime = stTime;
                                    slot.EndTime = edTime;
                                    slot.DurationMin = CalcDuration(stTime, edTime);
                                    slot.Title = title;
                                    slot.Description = GetXmlText(n, "Detail", "Description", "Summary");
                                    list.Add(slot);
                                }
                            }
                        }
                    }
                }

                if (list.Count > 0)
                {
                    sourceLabel = "ListenRadio 取得済み (CH 30066)";
                    list.Sort(CompareSlots);
                    return list;
                }
                notice = "ListenRadio から番組表を解析できなかったため、確認済みの主な番組を表示しています。";
            }
            catch (Exception ex)
            {
                notice = "ListenRadio から取得できませんでした (" + ex.Message + ")。確認済みの主な番組を表示しています。";
            }

            sourceLabel = "確認済み公式番組リスト";
            list = BuildFallback();
            list.Sort(CompareSlots);
            return list;
        }

        private static string GetString(Dictionary<string, object> o, params string[] keys)
        {
            for (int i = 0; i < keys.Length; i++)
            {
                if (o.ContainsKey(keys[i]) && o[keys[i]] != null)
                {
                    return Convert.ToString(o[keys[i]]).Trim();
                }
            }
            return "";
        }

        private static string GetXmlText(XmlNode parent, params string[] names)
        {
            for (int i = 0; i < names.Length; i++)
            {
                XmlNode child = parent.SelectSingleNode(names[i]);
                if (child != null && !string.IsNullOrWhiteSpace(child.InnerText))
                {
                    return child.InnerText.Trim();
                }
            }
            return "";
        }

        private static int CompareSlots(ProgramSlot a, ProgramSlot b)
        {
            if (a.DayOfWeek != b.DayOfWeek) return a.DayOfWeek.CompareTo(b.DayOfWeek);
            return string.CompareOrdinal(a.StartTime, b.StartTime);
        }

        private static List<ProgramSlot> BuildFallback()
        {
            List<ProgramSlot> list = new List<ProgramSlot>();
            for (int d = 1; d <= 5; d++)
            {
                list.Add(Make(d, "08:00", "09:00", 60, "朝のわったーシマ情報局", "朝の地域情報・交通情報"));
                list.Add(Make(d, "14:00", "14:45", 45, "わったーシマ情報局", "沖縄市の最新トピック"));
                list.Add(Make(d, "14:45", "14:55", 10, "沖縄市だより", "沖縄市からのお知らせ"));
            }
            list.Add(Make(1, "13:00", "14:00", 60, "南の島 カフェタイム", "お昼下がりのトークと音楽"));
            list.Add(Make(1, "17:00", "18:00", 60, "ふーちゃんの夢タイム", "夕方のトーク＆リクエスト"));
            list.Add(Make(1, "21:00", "21:30", 30, "ORANGE RANGEのコザ無料案内所", "コザ発レギュラー番組"));
            list.Add(Make(2, "16:00", "17:00", 60, "Sunset Wave", "ゲストトーク＆音楽"));
            list.Add(Make(3, "12:00", "13:00", 60, "なおみんとユンタクヒンタク", "お昼のゆんたく番組"));
            list.Add(Make(4, "15:00", "15:30", 30, "宜寿次 光の島うたWORLD", "島唄と沖縄の音楽"));
            list.Add(Make(4, "16:00", "17:00", 60, "Sunset Wave", "ゲストトーク＆音楽"));
            list.Add(Make(5, "21:00", "22:00", 60, "リーゼント良龍の今日もツイてる！", "金曜夜のトーク番組"));
            return list;
        }

        private static ProgramSlot Make(int day, string st, string ed, int dur, string title, string desc)
        {
            ProgramSlot s = new ProgramSlot();
            s.DayOfWeek = day;
            s.StartTime = st;
            s.EndTime = ed;
            s.DurationMin = dur;
            s.Title = title;
            s.Description = desc;
            return s;
        }
    }

    public class ScheduleModalForm : Form
    {
        private readonly Action<ProgramSlot> _onReserve;
        private readonly Label _statusLabel;
        private readonly Label _noticeLabel;
        private readonly ListView _listView;
        private readonly Button[] _dayButtons;
        private List<ProgramSlot> _allSlots = new List<ProgramSlot>();
        private int _selectedDay;

        private static readonly int[] DayValues = new int[] { 1, 2, 3, 4, 5, 6, 0 };
        private static readonly string[] DayLabels = new string[] { "月", "火", "水", "木", "金", "土", "日" };

        public ScheduleModalForm(Action<ProgramSlot> onReserve)
        {
            _onReserve = onReserve;
            _selectedDay = (int)DateTime.Now.DayOfWeek;

            Text = "オキラジ 番組表（ListenRadio CH 30066）";
            Size = new Size(700, 520);
            MinimumSize = new Size(580, 420);
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.FromArgb(21, 24, 32);
            ForeColor = Color.FromArgb(241, 242, 244);
            Font = new Font("Yu Gothic UI", 9.5f);

            Panel topPanel = new Panel();
            topPanel.Dock = DockStyle.Top;
            topPanel.Height = 56;
            topPanel.Padding = new Padding(16, 12, 16, 8);
            topPanel.BackColor = Color.FromArgb(21, 24, 32);

            Label titleLbl = new Label();
            titleLbl.Text = "オキラジ タイムスケジュール";
            titleLbl.Font = new Font("Yu Gothic UI", 12f, FontStyle.Bold);
            titleLbl.AutoSize = true;
            titleLbl.Location = new Point(16, 12);
            topPanel.Controls.Add(titleLbl);

            _statusLabel = new Label();
            _statusLabel.Text = "ListenRadio から取得中...";
            _statusLabel.ForeColor = Color.FromArgb(142, 150, 164);
            _statusLabel.AutoSize = true;
            _statusLabel.Location = new Point(18, 35);
            topPanel.Controls.Add(_statusLabel);

            Button refreshBtn = new Button();
            refreshBtn.Text = "再取得";
            refreshBtn.FlatStyle = FlatStyle.Flat;
            refreshBtn.BackColor = Color.FromArgb(38, 43, 54);
            refreshBtn.ForeColor = Color.White;
            refreshBtn.Size = new Size(80, 30);
            refreshBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            refreshBtn.Location = new Point(ClientSize.Width - 96, 14);
            refreshBtn.Click += delegate { LoadAsync(); };
            topPanel.Controls.Add(refreshBtn);

            _noticeLabel = new Label();
            _noticeLabel.Dock = DockStyle.Top;
            _noticeLabel.Height = 28;
            _noticeLabel.Padding = new Padding(16, 6, 16, 0);
            _noticeLabel.BackColor = Color.FromArgb(26, 29, 38);
            _noticeLabel.ForeColor = Color.FromArgb(184, 190, 202);
            _noticeLabel.Visible = false;

            FlowLayoutPanel tabPanel = new FlowLayoutPanel();
            tabPanel.Dock = DockStyle.Top;
            tabPanel.Height = 42;
            tabPanel.Padding = new Padding(14, 6, 14, 4);
            tabPanel.BackColor = Color.FromArgb(18, 21, 28);

            _dayButtons = new Button[7];
            for (int i = 0; i < 7; i++)
            {
                int dayVal = DayValues[i];
                Button btn = new Button();
                btn.Text = DayLabels[i];
                btn.FlatStyle = FlatStyle.Flat;
                btn.FlatAppearance.BorderSize = 0;
                btn.Size = new Size(76, 30);
                btn.Margin = new Padding(2, 0, 2, 0);
                btn.Click += delegate
                {
                    _selectedDay = dayVal;
                    UpdateTabStyles();
                    RenderList();
                };
                _dayButtons[i] = btn;
                tabPanel.Controls.Add(btn);
            }

            _listView = new ListView();
            _listView.Dock = DockStyle.Fill;
            _listView.View = View.Details;
            _listView.FullRowSelect = true;
            _listView.BackColor = Color.FromArgb(14, 16, 20);
            _listView.ForeColor = Color.FromArgb(241, 242, 244);
            _listView.BorderStyle = BorderStyle.None;
            _listView.Columns.Add("時間", 110);
            _listView.Columns.Add("長さ", 60);
            _listView.Columns.Add("番組名", 260);
            _listView.Columns.Add("内容", 230);

            Panel bottomPanel = new Panel();
            bottomPanel.Dock = DockStyle.Bottom;
            bottomPanel.Height = 52;
            bottomPanel.Padding = new Padding(16, 10, 16, 10);
            bottomPanel.BackColor = Color.FromArgb(18, 21, 28);

            Button reserveBtn = new Button();
            reserveBtn.Text = "選択した番組を予約録音";
            reserveBtn.FlatStyle = FlatStyle.Flat;
            reserveBtn.FlatAppearance.BorderSize = 0;
            reserveBtn.BackColor = Color.FromArgb(232, 72, 54);
            reserveBtn.ForeColor = Color.White;
            reserveBtn.Size = new Size(200, 32);
            reserveBtn.Dock = DockStyle.Right;
            reserveBtn.Click += delegate
            {
                if (_listView.SelectedItems.Count == 0)
                {
                    MessageBox.Show(this, "予約したい番組をリストから選択してください。", "番組表", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                ProgramSlot slot = _listView.SelectedItems[0].Tag as ProgramSlot;
                if (slot != null && _onReserve != null)
                {
                    _onReserve(slot);
                    Close();
                }
            };
            bottomPanel.Controls.Add(reserveBtn);

            Button officialBtn = new Button();
            officialBtn.Text = "ListenRadio を開く";
            officialBtn.FlatStyle = FlatStyle.Flat;
            officialBtn.FlatAppearance.BorderSize = 0;
            officialBtn.BackColor = Color.FromArgb(38, 43, 54);
            officialBtn.ForeColor = Color.White;
            officialBtn.Size = new Size(150, 32);
            officialBtn.Dock = DockStyle.Left;
            officialBtn.Click += delegate
            {
                try { Process.Start("https://listenradio.jp/"); } catch { }
            };
            bottomPanel.Controls.Add(officialBtn);

            Controls.Add(_listView);
            Controls.Add(tabPanel);
            Controls.Add(_noticeLabel);
            Controls.Add(topPanel);
            Controls.Add(bottomPanel);

            UpdateTabStyles();
            LoadAsync();
        }

        private void UpdateTabStyles()
        {
            for (int i = 0; i < 7; i++)
            {
                bool active = DayValues[i] == _selectedDay;
                _dayButtons[i].BackColor = active ? Color.FromArgb(232, 72, 54) : Color.FromArgb(28, 32, 42);
                _dayButtons[i].ForeColor = active ? Color.White : Color.FromArgb(170, 178, 190);
            }
        }

        private void LoadAsync()
        {
            _statusLabel.Text = "ListenRadio から取得中...";
            Task.Run(() =>
            {
                string src;
                string notice;
                List<ProgramSlot> slots = ListenRadioClient.FetchSchedule(out src, out notice);
                if (!IsDisposed)
                {
                    BeginInvoke((Action)(() =>
                    {
                        _allSlots = slots;
                        _statusLabel.Text = src;
                        if (!string.IsNullOrEmpty(notice))
                        {
                            _noticeLabel.Text = notice;
                            _noticeLabel.Visible = true;
                        }
                        else
                        {
                            _noticeLabel.Visible = false;
                        }
                        RenderList();
                    }));
                }
            });
        }

        private void RenderList()
        {
            _listView.Items.Clear();
            string nowHm = DateTime.Now.ToString("HH:mm");
            int today = (int)DateTime.Now.DayOfWeek;

            for (int i = 0; i < _allSlots.Count; i++)
            {
                ProgramSlot s = _allSlots[i];
                if (s.DayOfWeek != _selectedDay) continue;
                bool onAir = (_selectedDay == today && string.CompareOrdinal(nowHm, s.StartTime) >= 0 && string.CompareOrdinal(nowHm, s.EndTime) < 0);
                ListViewItem item = new ListViewItem(s.StartTime + " - " + s.EndTime + (onAir ? " [放送中]" : ""));
                item.SubItems.Add(s.DurationMin + "分");
                item.SubItems.Add(s.Title);
                item.SubItems.Add(s.Description ?? "");
                item.Tag = s;
                if (onAir)
                {
                    item.BackColor = Color.FromArgb(46, 30, 32);
                }
                _listView.Items.Add(item);
            }
        }
    }

    public class MainForm : Form
    {
        private readonly string _configPath;
        private AppConfig _config;
        private readonly string _ffmpegPath;
        private readonly string _ffplayPath;

        private Process _playProc;
        private CancellationTokenSource _playCts;
        private Process _recProc;
        private CancellationTokenSource _recCts;
        private DateTime _recStartTime;
        private int _recLimitSec;
        private string _recOutputPath;

        private readonly Label _clockLabel;
        private readonly Label _playStatusLabel;
        private readonly Button _playButton;
        private readonly TrackBar _volumeTrack;
        private readonly Label _volumeValueLabel;

        private readonly TextBox _recTitleBox;
        private readonly ComboBox _bitrateBox;
        private readonly ComboBox _durationBox;
        private readonly TextBox _saveDirBox;
        private readonly Button _recButton;
        private readonly Label _recTimerLabel;
        private readonly Label _recSizeLabel;

        private readonly CheckBox _schedEnableCheck;
        private readonly TextBox _schedTitleBox;
        private readonly TextBox _schedTimeBox;
        private readonly NumericUpDown _schedDurBox;
        private readonly CheckBox _schedDailyCheck;

        private readonly Label _logLabel;
        private readonly System.Windows.Forms.Timer _uiTimer;

        public MainForm()
        {
            string dataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "OkiradiStudio");
            Directory.CreateDirectory(dataDir);
            _configPath = Path.Combine(dataDir, "config.json");
            _config = LoadConfig();

            _ffmpegPath = ToolLocator.FindExecutable("ffmpeg");
            _ffplayPath = ToolLocator.FindExecutable("ffplay");

            Text = "オキラジ録音スタジオ — FM 85.4MHz";
            Size = new Size(740, 620);
            MinimumSize = new Size(660, 560);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(14, 16, 20);
            ForeColor = Color.FromArgb(241, 242, 244);
            Font = new Font("Yu Gothic UI", 9.5f);

            // Header
            Label brandLbl = new Label();
            brandLbl.Text = "オキラジ";
            brandLbl.Font = new Font("Yu Gothic UI", 20f, FontStyle.Bold);
            brandLbl.AutoSize = true;
            brandLbl.Location = new Point(22, 16);
            Controls.Add(brandLbl);

            Label freqLbl = new Label();
            freqLbl.Text = "FM 85.4MHz · 沖縄県沖縄市";
            freqLbl.ForeColor = Color.FromArgb(142, 150, 164);
            freqLbl.AutoSize = true;
            freqLbl.Location = new Point(146, 28);
            Controls.Add(freqLbl);

            Button timetableBtn = MakeSecondaryButton("番組表");
            timetableBtn.Size = new Size(88, 30);
            timetableBtn.Location = new Point(468, 22);
            timetableBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            timetableBtn.Click += delegate { OpenScheduleModal(); };
            Controls.Add(timetableBtn);

            _clockLabel = new Label();
            _clockLabel.Font = new Font("Consolas", 10f);
            _clockLabel.ForeColor = Color.FromArgb(152, 160, 173);
            _clockLabel.TextAlign = ContentAlignment.MiddleRight;
            _clockLabel.Size = new Size(148, 24);
            _clockLabel.Location = new Point(564, 25);
            _clockLabel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            Controls.Add(_clockLabel);

            // Player Card
            Panel playerCard = MakeCard(22, 68, 680, 112);
            playerCard.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(playerCard);

            Label pTitle = new Label();
            pTitle.Text = "ライブ配信（FMプラプラ）";
            pTitle.Font = new Font("Yu Gothic UI", 11f, FontStyle.Bold);
            pTitle.AutoSize = true;
            pTitle.Location = new Point(18, 14);
            playerCard.Controls.Add(pTitle);

            _playStatusLabel = new Label();
            _playStatusLabel.Text = "待機中";
            _playStatusLabel.ForeColor = Color.FromArgb(152, 160, 173);
            _playStatusLabel.TextAlign = ContentAlignment.MiddleRight;
            _playStatusLabel.Size = new Size(180, 22);
            _playStatusLabel.Location = new Point(482, 16);
            _playStatusLabel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            playerCard.Controls.Add(_playStatusLabel);

            _playButton = new Button();
            _playButton.Text = "ライブを聴く";
            _playButton.FlatStyle = FlatStyle.Flat;
            _playButton.FlatAppearance.BorderSize = 0;
            _playButton.BackColor = Color.FromArgb(241, 242, 244);
            _playButton.ForeColor = Color.FromArgb(14, 16, 20);
            _playButton.Font = new Font("Yu Gothic UI", 10f, FontStyle.Bold);
            _playButton.Size = new Size(156, 38);
            _playButton.Location = new Point(18, 52);
            _playButton.Click += delegate { TogglePlay(); };
            playerCard.Controls.Add(_playButton);

            Label volTitle = new Label();
            volTitle.Text = "音量";
            volTitle.ForeColor = Color.FromArgb(152, 160, 173);
            volTitle.AutoSize = true;
            volTitle.Location = new Point(428, 62);
            volTitle.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            playerCard.Controls.Add(volTitle);

            _volumeTrack = new TrackBar();
            _volumeTrack.Minimum = 0;
            _volumeTrack.Maximum = 100;
            _volumeTrack.Value = Math.Max(0, Math.Min(100, _config.Volume));
            _volumeTrack.TickStyle = TickStyle.None;
            _volumeTrack.Size = new Size(150, 32);
            _volumeTrack.Location = new Point(468, 56);
            _volumeTrack.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _volumeTrack.Scroll += delegate
            {
                _config.Volume = _volumeTrack.Value;
                _volumeValueLabel.Text = _config.Volume + "%";
                SaveConfig();
            };
            playerCard.Controls.Add(_volumeTrack);

            _volumeValueLabel = new Label();
            _volumeValueLabel.Font = new Font("Consolas", 9.5f);
            _volumeValueLabel.ForeColor = Color.FromArgb(152, 160, 173);
            _volumeValueLabel.Text = _config.Volume + "%";
            _volumeValueLabel.Size = new Size(44, 22);
            _volumeValueLabel.Location = new Point(622, 62);
            _volumeValueLabel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            playerCard.Controls.Add(_volumeValueLabel);

            // Recorder Card
            Panel recCard = MakeCard(22, 194, 680, 212);
            recCard.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(recCard);

            Label rTitle = new Label();
            rTitle.Text = "MP3 録音コントロール";
            rTitle.Font = new Font("Yu Gothic UI", 11f, FontStyle.Bold);
            rTitle.AutoSize = true;
            rTitle.Location = new Point(18, 14);
            recCard.Controls.Add(rTitle);

            AddFieldLabel(recCard, "タイトル", 18, 49);
            _recTitleBox = MakeTextBox(92, 46, 568);
            _recTitleBox.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            recCard.Controls.Add(_recTitleBox);

            AddFieldLabel(recCard, "音質 (kbps)", 18, 86);
            _bitrateBox = new ComboBox();
            _bitrateBox.DropDownStyle = ComboBoxStyle.DropDownList;
            _bitrateBox.BackColor = Color.FromArgb(14, 16, 20);
            _bitrateBox.ForeColor = Color.White;
            _bitrateBox.Items.AddRange(new object[] { "64", "96", "128", "192", "320" });
            _bitrateBox.SelectedItem = _config.Bitrate.ToString();
            if (_bitrateBox.SelectedIndex < 0) _bitrateBox.SelectedIndex = 2;
            _bitrateBox.Location = new Point(92, 83);
            _bitrateBox.Size = new Size(120, 28);
            _bitrateBox.SelectedIndexChanged += delegate
            {
                int br;
                if (int.TryParse(Convert.ToString(_bitrateBox.SelectedItem), out br))
                {
                    _config.Bitrate = br;
                    SaveConfig();
                }
            };
            recCard.Controls.Add(_bitrateBox);

            AddFieldLabel(recCard, "自動停止", 260, 86);
            _durationBox = new ComboBox();
            _durationBox.DropDownStyle = ComboBoxStyle.DropDownList;
            _durationBox.BackColor = Color.FromArgb(14, 16, 20);
            _durationBox.ForeColor = Color.White;
            _durationBox.Items.AddRange(new object[] { "手動停止", "15分", "30分", "60分", "90分", "120分" });
            _durationBox.SelectedIndex = 0;
            _durationBox.Location = new Point(326, 83);
            _durationBox.Size = new Size(130, 28);
            recCard.Controls.Add(_durationBox);

            AddFieldLabel(recCard, "保存先", 18, 123);
            _saveDirBox = MakeTextBox(92, 120, 424);
            _saveDirBox.Text = _config.SaveDir;
            _saveDirBox.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            recCard.Controls.Add(_saveDirBox);

            Button browseBtn = MakeSecondaryButton("参照");
            browseBtn.Size = new Size(64, 28);
            browseBtn.Location = new Point(524, 119);
            browseBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            browseBtn.Click += delegate { ChooseFolder(); };
            recCard.Controls.Add(browseBtn);

            Button openBtn = MakeSecondaryButton("開く");
            openBtn.Size = new Size(64, 28);
            openBtn.Location = new Point(596, 119);
            openBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            openBtn.Click += delegate { OpenFolder(); };
            recCard.Controls.Add(openBtn);

            _recButton = new Button();
            _recButton.Text = "MP3で録音開始";
            _recButton.FlatStyle = FlatStyle.Flat;
            _recButton.FlatAppearance.BorderSize = 0;
            _recButton.BackColor = Color.FromArgb(232, 72, 54);
            _recButton.ForeColor = Color.White;
            _recButton.Font = new Font("Yu Gothic UI", 10f, FontStyle.Bold);
            _recButton.Size = new Size(168, 38);
            _recButton.Location = new Point(18, 158);
            _recButton.Click += delegate { ToggleRecord(); };
            recCard.Controls.Add(_recButton);

            _recSizeLabel = new Label();
            _recSizeLabel.Font = new Font("Consolas", 10.5f);
            _recSizeLabel.ForeColor = Color.FromArgb(152, 160, 173);
            _recSizeLabel.TextAlign = ContentAlignment.MiddleRight;
            _recSizeLabel.Text = "0.00 MB";
            _recSizeLabel.Size = new Size(100, 26);
            _recSizeLabel.Location = new Point(440, 164);
            _recSizeLabel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            recCard.Controls.Add(_recSizeLabel);

            _recTimerLabel = new Label();
            _recTimerLabel.Font = new Font("Consolas", 14.5f, FontStyle.Bold);
            _recTimerLabel.ForeColor = Color.FromArgb(241, 242, 244);
            _recTimerLabel.TextAlign = ContentAlignment.MiddleRight;
            _recTimerLabel.Text = "00:00:00";
            _recTimerLabel.Size = new Size(116, 28);
            _recTimerLabel.Location = new Point(544, 162);
            _recTimerLabel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            recCard.Controls.Add(_recTimerLabel);

            // Schedule Card
            Panel schedCard = MakeCard(22, 420, 680, 106);
            schedCard.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(schedCard);

            Label sTitle = new Label();
            sTitle.Text = "タイマー予約録音";
            sTitle.Font = new Font("Yu Gothic UI", 11f, FontStyle.Bold);
            sTitle.AutoSize = true;
            sTitle.Location = new Point(18, 14);
            schedCard.Controls.Add(sTitle);

            _schedEnableCheck = new CheckBox();
            _schedEnableCheck.Text = "予約を有効にする";
            _schedEnableCheck.Checked = _config.ScheduleEnabled;
            _schedEnableCheck.AutoSize = true;
            _schedEnableCheck.Location = new Point(528, 14);
            _schedEnableCheck.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _schedEnableCheck.CheckedChanged += delegate { PersistScheduleFields(); };
            schedCard.Controls.Add(_schedEnableCheck);

            AddFieldLabel(schedCard, "番組名", 18, 56);
            _schedTitleBox = MakeTextBox(70, 53, 190);
            _schedTitleBox.Text = string.IsNullOrEmpty(_config.ScheduleTitle) ? "オキラジ予約録音" : _config.ScheduleTitle;
            _schedTitleBox.TextChanged += delegate { PersistScheduleFields(); };
            schedCard.Controls.Add(_schedTitleBox);

            AddFieldLabel(schedCard, "開始 (HH:MM)", 276, 56);
            _schedTimeBox = MakeTextBox(362, 53, 66);
            _schedTimeBox.Text = string.IsNullOrEmpty(_config.ScheduleTime) ? "12:00" : _config.ScheduleTime;
            _schedTimeBox.TextChanged += delegate { PersistScheduleFields(); };
            schedCard.Controls.Add(_schedTimeBox);

            AddFieldLabel(schedCard, "分", 442, 56);
            _schedDurBox = new NumericUpDown();
            _schedDurBox.Minimum = 1;
            _schedDurBox.Maximum = 720;
            _schedDurBox.Value = Math.Max(1, Math.Min(720, _config.ScheduleDurationMin > 0 ? _config.ScheduleDurationMin : 60));
            _schedDurBox.BackColor = Color.FromArgb(14, 16, 20);
            _schedDurBox.ForeColor = Color.White;
            _schedDurBox.Location = new Point(464, 53);
            _schedDurBox.Size = new Size(64, 26);
            _schedDurBox.ValueChanged += delegate { PersistScheduleFields(); };
            schedCard.Controls.Add(_schedDurBox);

            _schedDailyCheck = new CheckBox();
            _schedDailyCheck.Text = "毎日くり返す";
            _schedDailyCheck.Checked = _config.ScheduleDaily;
            _schedDailyCheck.AutoSize = true;
            _schedDailyCheck.Location = new Point(544, 55);
            _schedDailyCheck.CheckedChanged += delegate { PersistScheduleFields(); };
            schedCard.Controls.Add(_schedDailyCheck);

            _logLabel = new Label();
            _logLabel.Text = "準備完了 — 再生またはMP3録音ボタンを押してください。";
            _logLabel.ForeColor = Color.FromArgb(120, 128, 142);
            _logLabel.Location = new Point(24, 538);
            _logLabel.Size = new Size(676, 24);
            _logLabel.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(_logLabel);

            _uiTimer = new System.Windows.Forms.Timer();
            _uiTimer.Interval = 1000;
            _uiTimer.Tick += delegate { OnTick(); };
            _uiTimer.Start();

            FormClosing += delegate
            {
                StopRecord();
                StopPlay();
                SaveConfig();
            };

            if (_ffmpegPath == null)
            {
                _logLabel.Text = "注意: ffmpeg.exe が見つかりません。同梱の install_ffmpeg.bat または同じフォルダへ配置してください。";
            }
        }

        private Panel MakeCard(int x, int y, int w, int h)
        {
            Panel p = new Panel();
            p.Location = new Point(x, y);
            p.Size = new Size(w, h);
            p.BackColor = Color.FromArgb(21, 24, 32);
            p.BorderStyle = BorderStyle.FixedSingle;
            return p;
        }

        private Button MakeSecondaryButton(string text)
        {
            Button b = new Button();
            b.Text = text;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.BackColor = Color.FromArgb(38, 43, 54);
            b.ForeColor = Color.FromArgb(241, 242, 244);
            return b;
        }

        private TextBox MakeTextBox(int x, int y, int w)
        {
            TextBox tb = new TextBox();
            tb.Location = new Point(x, y);
            tb.Size = new Size(w, 26);
            tb.BackColor = Color.FromArgb(14, 16, 20);
            tb.ForeColor = Color.FromArgb(241, 242, 244);
            tb.BorderStyle = BorderStyle.FixedSingle;
            return tb;
        }

        private void AddFieldLabel(Control parent, string text, int x, int y)
        {
            Label lbl = new Label();
            lbl.Text = text;
            lbl.ForeColor = Color.FromArgb(142, 150, 164);
            lbl.AutoSize = true;
            lbl.Location = new Point(x, y);
            parent.Controls.Add(lbl);
        }

        private AppConfig LoadConfig()
        {
            string defaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Okiradi");
            Directory.CreateDirectory(defaultDir);
            try
            {
                if (File.Exists(_configPath))
                {
                    JavaScriptSerializer ser = new JavaScriptSerializer();
                    AppConfig cfg = ser.Deserialize<AppConfig>(File.ReadAllText(_configPath, Encoding.UTF8));
                    if (cfg != null)
                    {
                        if (string.IsNullOrWhiteSpace(cfg.SaveDir)) cfg.SaveDir = defaultDir;
                        if (cfg.Bitrate <= 0) cfg.Bitrate = 128;
                        if (cfg.Volume < 0 || cfg.Volume > 100) cfg.Volume = 85;
                        return cfg;
                    }
                }
            }
            catch { }
            AppConfig fallback = new AppConfig();
            fallback.SaveDir = defaultDir;
            fallback.Bitrate = 128;
            fallback.Volume = 85;
            fallback.ScheduleTitle = "オキラジ予約録音";
            fallback.ScheduleTime = "12:00";
            fallback.ScheduleDurationMin = 60;
            fallback.ScheduleDaily = true;
            return fallback;
        }

        private void SaveConfig()
        {
            try
            {
                JavaScriptSerializer ser = new JavaScriptSerializer();
                File.WriteAllText(_configPath, ser.Serialize(_config), Encoding.UTF8);
            }
            catch { }
        }

        private void PersistScheduleFields()
        {
            _config.ScheduleEnabled = _schedEnableCheck.Checked;
            _config.ScheduleTitle = _schedTitleBox.Text.Trim();
            _config.ScheduleTime = _schedTimeBox.Text.Trim();
            _config.ScheduleDurationMin = (int)_schedDurBox.Value;
            _config.ScheduleDaily = _schedDailyCheck.Checked;
            SaveConfig();
        }

        private void ChooseFolder()
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.SelectedPath = _saveDirBox.Text;
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    _saveDirBox.Text = dlg.SelectedPath;
                    _config.SaveDir = dlg.SelectedPath;
                    SaveConfig();
                }
            }
        }

        private void OpenFolder()
        {
            string dir = _saveDirBox.Text.Trim();
            if (dir.Length == 0) return;
            Directory.CreateDirectory(dir);
            try { Process.Start("explorer.exe", dir); } catch { }
        }

        private void OpenScheduleModal()
        {
            ScheduleModalForm modal = new ScheduleModalForm((slot) =>
            {
                _schedTitleBox.Text = slot.Title;
                _schedTimeBox.Text = slot.StartTime;
                _schedDurBox.Value = Math.Max(1, Math.Min(720, slot.DurationMin));
                _schedEnableCheck.Checked = true;
                PersistScheduleFields();
                Log("予約登録しました: " + slot.Title + " (" + slot.StartTime + " / " + slot.DurationMin + "分)");
            });
            modal.ShowDialog(this);
        }

        private void TogglePlay()
        {
            if (_playProc != null)
            {
                StopPlay();
            }
            else
            {
                StartPlay();
            }
        }

        private void StartPlay()
        {
            if (_ffplayPath == null)
            {
                MessageBox.Show(this, "ffplay.exe が見つかりません。\ninstall_ffmpeg.bat を実行するか、ffmpeg/ffplay を同じフォルダへ配置してください。", "オキラジ録音スタジオ", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = _ffplayPath;
            psi.Arguments = "-nodisp -autoexit -loglevel error -volume " + _config.Volume + " -i pipe:0";
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;

            try
            {
                _playProc = Process.Start(psi);
                _playCts = new CancellationTokenSource();
                _playButton.Text = "再生停止";
                _playButton.BackColor = Color.FromArgb(38, 43, 54);
                _playButton.ForeColor = Color.White;
                _playStatusLabel.Text = "ライブ再生中";
                Log("オキラジ (FM 85.4MHz) のライブ再生を開始しました。");

                FmplaplaClient.RunPipeLoop(
                    _playProc,
                    _playCts.Token,
                    (err) => LogAsync("再接続中: " + err),
                    () => SafeInvoke(() => { if (_playProc == null) _playStatusLabel.Text = "待機中"; }));
            }
            catch (Exception ex)
            {
                _playProc = null;
                MessageBox.Show(this, "再生を開始できませんでした: " + ex.Message, "エラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void StopPlay()
        {
            if (_playCts != null)
            {
                try { _playCts.Cancel(); } catch { }
                _playCts = null;
            }
            if (_playProc != null)
            {
                try { if (!_playProc.HasExited) _playProc.Kill(); } catch { }
                _playProc = null;
            }
            _playButton.Text = "ライブを聴く";
            _playButton.BackColor = Color.FromArgb(241, 242, 244);
            _playButton.ForeColor = Color.FromArgb(14, 16, 20);
            _playStatusLabel.Text = "待機中";
        }

        private void ToggleRecord()
        {
            if (_recProc != null)
            {
                StopRecord();
            }
            else
            {
                StartRecord(null, -1);
            }
        }

        private int SelectedDurationMinutes()
        {
            switch (_durationBox.SelectedIndex)
            {
                case 1: return 15;
                case 2: return 30;
                case 3: return 60;
                case 4: return 90;
                case 5: return 120;
                default: return 0;
            }
        }

        private void StartRecord(string overrideTitle, int overrideDurMin)
        {
            if (_ffmpegPath == null)
            {
                MessageBox.Show(this, "ffmpeg.exe が見つかりません。\ninstall_ffmpeg.bat を実行するか、ffmpeg.exe を同じフォルダへ配置してください。", "オキラジ録音スタジオ", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (_recProc != null) return;

            string dir = _saveDirBox.Text.Trim();
            Directory.CreateDirectory(dir);
            _config.SaveDir = dir;
            SaveConfig();

            DateTime now = DateTime.Now;
            string stamp = now.ToString("yyyyMMdd_HHmmss");
            string title = string.IsNullOrWhiteSpace(overrideTitle)
                ? (_recTitleBox.Text.Trim().Length > 0 ? _recTitleBox.Text.Trim() : "オキラジ_" + stamp)
                : overrideTitle.Trim();
            int bitrate = _config.Bitrate > 0 ? _config.Bitrate : 128;
            int durMin = overrideDurMin >= 0 ? overrideDurMin : SelectedDurationMinutes();

            string outFile = Path.Combine(dir, FileSafety.SanitizeFilename(title) + "_" + stamp + ".mp3");
            string safeMetaTitle = title.Replace("\"", "'");

            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = _ffmpegPath;
            psi.Arguments = string.Format(
                "-hide_banner -loglevel error -y -i pipe:0 -vn -c:a libmp3lame -b:a {0}k -ar 48000 -ac 2 -id3v2_version 3 -metadata title=\"{1}\" -metadata artist=\"オキラジ (FM 85.4MHz)\" -metadata album=\"FMプラプラ 録音\" -metadata date=\"{2}\" \"{3}\"",
                bitrate, safeMetaTitle, now.ToString("yyyy-MM-dd"), outFile);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;

            try
            {
                _recProc = Process.Start(psi);
                _recCts = new CancellationTokenSource();
                _recStartTime = now;
                _recLimitSec = durMin * 60;
                _recOutputPath = outFile;

                _recButton.Text = "録音停止して保存";
                _recButton.BackColor = Color.FromArgb(46, 32, 34);
                _recButton.ForeColor = Color.FromArgb(255, 138, 122);
                Log("MP3録音を開始しました: " + Path.GetFileName(outFile) + " (" + bitrate + " kbps)");

                FmplaplaClient.RunPipeLoop(
                    _recProc,
                    _recCts.Token,
                    (err) => LogAsync("録音再接続中: " + err),
                    null);
            }
            catch (Exception ex)
            {
                _recProc = null;
                MessageBox.Show(this, "録音を開始できませんでした: " + ex.Message, "エラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void StopRecord()
        {
            if (_recCts != null)
            {
                try { _recCts.Cancel(); } catch { }
                _recCts = null;
            }
            if (_recProc != null)
            {
                Process p = _recProc;
                _recProc = null;
                try { p.StandardInput.Close(); } catch { }
                try { if (!p.WaitForExit(5000)) p.Kill(); } catch { }
            }
            _recButton.Text = "MP3で録音開始";
            _recButton.BackColor = Color.FromArgb(232, 72, 54);
            _recButton.ForeColor = Color.White;
            if (!string.IsNullOrEmpty(_recOutputPath))
            {
                Log("MP3録音を保存しました: " + _recOutputPath);
            }
        }

        private void OnTick()
        {
            DateTime now = DateTime.Now;
            _clockLabel.Text = now.ToString("yyyy/MM/dd HH:mm:ss");

            if (_recProc != null)
            {
                TimeSpan elapsed = now - _recStartTime;
                _recTimerLabel.Text = string.Format("{0:00}:{1:00}:{2:00}", (int)elapsed.TotalHours, elapsed.Minutes, elapsed.Seconds);
                if (!string.IsNullOrEmpty(_recOutputPath) && File.Exists(_recOutputPath))
                {
                    double mb = (double)new FileInfo(_recOutputPath).Length / (1024.0 * 1024.0);
                    _recSizeLabel.Text = mb.ToString("0.00") + " MB";
                }
                if (_recLimitSec > 0 && elapsed.TotalSeconds >= _recLimitSec)
                {
                    StopRecord();
                }
            }

            if (_schedEnableCheck.Checked && _recProc == null)
            {
                string hm = now.ToString("HH:mm");
                string target = _schedTimeBox.Text.Trim();
                string runKey = now.ToString("yyyy-MM-dd") + "_" + target;
                if (hm == target && _config.ScheduleLastRunKey != runKey)
                {
                    _config.ScheduleLastRunKey = runKey;
                    if (!_schedDailyCheck.Checked)
                    {
                        _schedEnableCheck.Checked = false;
                        _config.ScheduleEnabled = false;
                    }
                    SaveConfig();
                    StartRecord(_schedTitleBox.Text.Trim(), (int)_schedDurBox.Value);
                }
            }
        }

        private void Log(string msg)
        {
            _logLabel.Text = msg;
        }

        private void LogAsync(string msg)
        {
            SafeInvoke(() => Log(msg));
        }

        private void SafeInvoke(Action action)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(action); } catch { }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }
}
