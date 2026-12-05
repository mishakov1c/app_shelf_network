using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using System.Net;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Reflection;
using AppShelf;

[assembly: AssemblyTitle("NetworkPlugin")]
[assembly: AssemblyVersion("1.2.3.0")]
[assembly: AssemblyFileVersion("1.2.3.0")]

namespace AppShelf.Network
{
    internal static partial class NetworkPlugin
    {
        private const string Id = "appshelf.network";
        private const string Version = "1.2.3";
        private static Dispatcher dispatcher;
        private static Window reportWindow, settingsWindow;
        private static TextBox reportBox;
        private static Button refreshButton, copyReportButton;
        private static StackPanel reportLayout;
        private static ReportSnapshot displayedReport;
        private static readonly HashSet<string> expandedReportSections = new HashSet<string>(StringComparer.Ordinal);
        private static string dataDirectory;
        private static NetworkSettings settings;
        private static DispatcherTimer monitor;
        private static bool backgroundStarted, pending, reportPending;
        private static int generation, exitCode;
        private static string firstResult, secondResult, routeResult;
        private static DispatcherTimer exitMonitor;
        private static CancellationTokenSource exitCancellation;
        private static ExitLocation exitLocation;
        private static bool exitFailed, exitRu = true;
        private static DateTime exitLastSuccess, exitLastAttempt;
        private static int exitFailureCount;
        private static string exitError;

        [STAThread]
        private static int Main()
        {
            try
            {
                AppContext.SetSwitch("Switch.System.Net.DontEnableSystemDefaultTlsVersions", false);
                AppContext.SetSwitch("Switch.System.Net.DontEnableSchUseStrongCrypto", false);
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)0;
            }
            catch (NotSupportedException) { }
            Application app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            dispatcher = Dispatcher.CurrentDispatcher;
            Thread worker = new Thread(RunProtocol) { IsBackground = true };
            worker.Start();
            app.Run();
            worker.Join(1000);
            return exitCode;
        }

        private static void RunProtocol()
        {
            try
            {
                using (Stream input = Console.OpenStandardInput())
                using (Stream output = Console.OpenStandardOutput())
                {
                    bool ready = false;
                    int previousId = 0;
                    while (true)
                    {
                        PluginRequest request = PluginFrame.Read<PluginRequest>(input);
                        if (request.ApiVersion != 1 || request.Id <= previousId ||
                            (!ready && request.Method != "hello") || (ready && request.Method == "hello"))
                            throw new InvalidDataException("Invalid request sequence.");
                        previousId = request.Id;
                        PluginResponse reply = new PluginResponse { ApiVersion = 1, Id = request.Id, Ok = true };
                        try
                        {
                            dispatcher.Invoke(new Action(delegate { Handle(request, reply); }));
                        }
                        catch (Exception)
                        {
                            reply = new PluginResponse { ApiVersion = 1, Id = request.Id, Ok = false, Error = "Unable to perform the requested operation." };
                        }
                        PluginFrame.Write(output, reply);
                        if (request.Method == "hello")
                        {
                            if (!reply.Ok) break;
                            ready = true;
                        }
                        if (request.Method == "shutdown") break;
                    }
                }
            }
            catch (EndOfStreamException) { }
            catch (Exception ex)
            {
                exitCode = 1;
                // Diagnostics belong on stderr, never in the framed stdout stream.
                try { Console.Error.WriteLine("NetworkPlugin IPC terminated: " + ex.GetType().Name + ": " + ex.Message); }
                catch (IOException) { }
            }
            finally
            {
                try { dispatcher.BeginInvoke(new Action(delegate { Application.Current.Shutdown(); })); }
                catch (InvalidOperationException) { }
            }
        }

        // Only the STA owns settings, timers, snapshots and windows.
        private static void Handle(PluginRequest request, PluginResponse reply)
        {
            switch (request.Method)
            {
                case "hello":
                    if (request.PluginId != Id || request.PluginVersion != Version ||
                        String.IsNullOrEmpty(request.DataDirectory) || !Path.IsPathRooted(request.DataDirectory))
                        throw new InvalidDataException("Incompatible handshake.");
                    dataDirectory = Path.GetFullPath(request.DataDirectory);
                    Directory.CreateDirectory(dataDirectory);
                    settings = NetworkSettings.Load(dataDirectory);
                    exitRu = String.IsNullOrEmpty(request.Locale) || request.Locale.StartsWith("ru", StringComparison.OrdinalIgnoreCase);
                    ResetResults();
                    reply.PluginId = Id; reply.PluginVersion = Version;
                    reply.Commands = new[] { new PluginCommand { Id = "open", Label = "Диагностика сети" } };
                    break;
                case "invoke":
                    if (request.CommandId != "open") throw new InvalidOperationException();
                    OpenReport(); break;
                case "settings": OpenSettings(); break;
                case "startBackground":
                    if (backgroundStarted) throw new InvalidOperationException();
                    backgroundStarted = true;
                    monitor = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
                    monitor.Tick += delegate { RefreshMonitor(); };
                    exitMonitor = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
                    exitMonitor.Tick += delegate { RefreshExitLocation(); };
                    UpdateMonitor(); UpdateExitMonitor(); break;
                case "getWidgets": reply.Widgets = Snapshot(); break;
                case "ping": break;
                case "shutdown":
                    recoveryCancellation.Cancel();
                    generation++;
                    if (exitMonitor != null) { exitMonitor.Stop(); exitMonitor = null; }
                    if (exitCancellation != null) exitCancellation.Cancel();
                    if (monitor != null) { monitor.Stop(); monitor = null; }
                    break;
                default: throw new InvalidOperationException();
            }
        }

        private static void ResetResults()
        {
            firstResult = secondResult = routeResult = settings.ShowNetwork ? "Проверяем…" : "Выключено";
            vpnResult = settings.VpnEnabled ? "Проверяем…" : "VPN-модуль выключен";
        }

        private static void UpdateMonitor()
        {
            if (monitor == null) return;
            if (!settings.ShowNetwork && !(settings.VpnEnabled && settings.ShowVpnIndicator)) { monitor.Stop(); return; }
            monitor.Start(); RefreshMonitor();
        }

        private static async void RefreshMonitor()
        {
            if ((!settings.ShowNetwork && !(settings.VpnEnabled && settings.ShowVpnIndicator)) || pending) return;
            pending = true;
            int version = generation;
            NetworkSettings captured = settings;
            try
            {
                Task<string> first = captured.ShowNetwork ? NetworkChecks.ProbeAsync(NetworkChecks.Resolve(captured,1),1) : Task.FromResult("Выключено");
                Task<string> second = captured.ShowNetwork ? NetworkChecks.ProbeAsync(NetworkChecks.Resolve(captured,2),2) : Task.FromResult("Выключено");
                Task<string> route = captured.ShowNetwork ? Task.Run(new Func<string>(NetworkProbes.RouteSummary)) : Task.FromResult("Выключено");
                Task<string> vpn = captured.VpnEnabled && captured.ShowVpnIndicator ?
                    Task.Run(delegate { try { return VpnModule.ReadStatus(captured); } catch (Exception) { return "Ошибка проверки TUN"; } }) : Task.FromResult("VPN-модуль выключен");
                await Task.WhenAll(first, second, route, vpn);
                if (version != generation) return;
                firstResult = first.Result; secondResult = second.Result; routeResult = route.Result;
                vpnResult = vpn.Result;
            }
            catch (Exception)
            {
                if (version == generation && settings.ShowNetwork)
                    firstResult = secondResult = routeResult = "Ошибка проверки";
            }
            finally
            {
                pending = false;
                if (version != generation && backgroundStarted && monitor != null) RefreshMonitor();
            }
        }

        private static string ExitText(string ru, string en) { return exitRu ? ru : en; }

        private static void UpdateExitMonitor()
        {
            if (exitMonitor == null) return;
            exitMonitor.Stop();
            if (exitCancellation != null) exitCancellation.Cancel();
            exitLocation = null; exitFailed = false; exitLastSuccess = DateTime.MinValue;
            exitLastAttempt = DateTime.MinValue; exitFailureCount = 0; exitError = null;
            if (settings.ShowExitCountry) RefreshExitLocation();
        }

        private static string DescribeExitError(Exception error, bool cancelled)
        {
            if (cancelled) return ExitText("Тайм-аут запроса", "Request timeout");
            WebException web = error as WebException;
            if (web != null)
            {
                using (WebResponse response = web.Response)
                {
                    HttpWebResponse http = response as HttpWebResponse;
                    if (http != null) return "HTTP " + (int)http.StatusCode;
                }
                return ExitText("Ошибка сети: ", "Network error: ") + web.Status;
            }
            if (error is InvalidDataException || error is ArgumentException)
                return ExitText("Некорректный ответ сервиса", "Invalid provider response");
            if (error is IOException) return ExitText("Ошибка чтения ответа", "Response read error");
            return ExitText("Ошибка запроса", "Request failed");
        }

        private static async void RefreshExitLocation()
        {
            if (exitMonitor == null || !settings.ShowExitCountry || exitCancellation != null) return;
            exitMonitor.Stop();
            int version = generation;
            CancellationTokenSource request = new CancellationTokenSource();
            exitCancellation = request;
            exitLastAttempt = DateTime.Now;
            request.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                ExitLocation value = await ExitLocation.QueryAsync(request.Token);
                if (version == generation && settings.ShowExitCountry)
                {
                    request.Token.ThrowIfCancellationRequested();
                    exitLocation = value; exitFailed = false; exitLastSuccess = DateTime.Now;
                    exitFailureCount = 0; exitError = null;
                }
            }
            catch (Exception error)
            {
                if (version == generation && settings.ShowExitCountry)
                {
                    exitFailed = true;
                    exitFailureCount = Math.Min(4, exitFailureCount + 1);
                    exitError = DescribeExitError(error, request.IsCancellationRequested);
                }
            }
            finally
            {
                exitCancellation = null; request.Dispose();
                if (displayedReport != null && reportLayout != null && settings.ShowExitCountry && !reportPending)
                    RenderDiagnosticReport(displayedReport);
                if (exitMonitor != null && settings.ShowExitCountry)
                {
                    if (version != generation) RefreshExitLocation();
                    else
                    {
                        // Three quick retries per failure streak, then normal polling.
                        exitMonitor.Interval = TimeSpan.FromSeconds(exitFailed && exitFailureCount <= 3 ? 15 : 60);
                        exitMonitor.Start();
                    }
                }
            }
        }

        private static string ExitIndicator()
        {
            if (exitLocation == null) return exitFailed ? ExitText("Нет данных", "Unavailable") : ExitText("Проверяем…", "Checking…");
            string country = exitLocation.CountryName(exitRu);
            if (exitFailed || DateTime.Now - exitLastSuccess > TimeSpan.FromSeconds(75))
                return country + ExitText(" · не подтверждена", " · unconfirmed");
            return country;
        }

        private static string ExitReport()
        {
            if (!settings.ShowExitCountry) return "";
            StringBuilder result = new StringBuilder(ExitText("Страна выхода (измеренный маршрут)", "Exit country (measured route)"));
            result.AppendLine().AppendLine(ExitIndicator());
            if (exitLastAttempt != DateTime.MinValue) result.AppendLine(ExitText("Последняя попытка: ", "Last attempt: ") + exitLastAttempt.ToString("g"));
            if (exitFailed) result.AppendLine(ExitText("Причина: ", "Reason: ") + exitError);
            if (exitLocation != null)
            {
                result.AppendLine(ExitText("Последний успешный IP: ", "Last successful IP: ") + exitLocation.Address);
                result.AppendLine(ExitText("Последняя успешная проверка: ", "Last successful check: ") + exitLastSuccess.ToString("g"));
            }
            result.AppendLine(ExitText("Источник: Cloudflare /cdn-cgi/trace; город не предоставляется.", "Source: Cloudflare /cdn-cgi/trace; city is not provided."));
            result.Append(ExitText("Маршрут к другим сайтам может отличаться. Это не выбранный сервер VPN.", "Other sites may use a different route. This is not the selected VPN server."));
            return result.ToString();
        }

        private static string Bound(string value, int limit)
        {
            if (String.IsNullOrWhiteSpace(value)) return "Нет данных";
            value = value.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
            return value.Length <= limit ? value : value.Substring(0, limit - 1) + "…";
        }

        private static PluginWidget Indicator(string id, string title, string result, bool hideTitle = false)
        {
            return new PluginWidget { Id = id, Title = Bound(title,100), Kind = "indicator", HideIndicatorTitle = hideTitle,
                Elements = new[] { new PluginWidgetElement { Type = "text", Label = Bound(result,240) },
                    new PluginWidgetElement { Type = "action", Label = "Подробнее", CommandId = "open" } } };
        }

        private static PluginWidget[] Snapshot()
        {
            NetworkChecks.Target first = NetworkChecks.Resolve(settings,1), second = NetworkChecks.Resolve(settings,2);
            List<PluginWidget> widgets = new List<PluginWidget> {
                Indicator("network1", NetworkChecks.Label(first,1), NetworkChecks.CompactResult(first,firstResult)),
                Indicator("network2", NetworkChecks.Label(second,2), NetworkChecks.CompactResult(second,secondResult)),
                Indicator("route", "Маршрут", NetworkChecks.CompactRoute(routeResult),
                    settings.ShowNetwork && !String.IsNullOrWhiteSpace(routeResult) &&
                    routeResult.StartsWith("Маршрут: ", StringComparison.Ordinal) &&
                    !String.IsNullOrWhiteSpace(NetworkChecks.CompactRoute(routeResult)) &&
                    routeResult != "Маршрут: неизвестен")
            };
            if (settings.VpnEnabled && settings.ShowVpnIndicator) widgets.Add(Indicator("tun", "VPN / TUN", vpnResult));
            if (settings.ShowExitCountry) widgets.Add(Indicator("exit-country", ExitText("Страна выхода", "Exit country"), ExitIndicator(),
                exitLocation != null && !exitFailed && DateTime.Now - exitLastSuccess <= TimeSpan.FromSeconds(75)));
            return widgets.ToArray();
        }

        private static void Activate(Window window)
        {
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
        }

        internal sealed class ReportSnapshot
        {
            public NetworkProbes.LocalDiagnostics Local;
            public NetworkChecks.DiagnosticProbe[] Probes;
            public NetworkProbes.ConnectivitySnapshot Connectivity;
            public string ChecksReport;
        }

        private static readonly Brush ReportGood = new SolidColorBrush(Color.FromRgb(94,213,161));
        private static readonly Brush ReportWarn = new SolidColorBrush(Color.FromRgb(245,196,117));

        private static Border ReportCard(UIElement content)
        {
            return new Border { Child=content, Background=PluginTheme.Surface, BorderBrush=PluginTheme.BorderColor,
                BorderThickness=new Thickness(1), CornerRadius=new CornerRadius(9), Padding=new Thickness(12),
                Margin=new Thickness(0,0,0,8) };
        }

        private static void ReportHeading(string value)
        {
            TextBlock label=PluginTheme.Label(value,15);
            label.FontWeight=FontWeights.SemiBold; label.Margin=new Thickness(0,10,0,8);
            reportLayout.Children.Add(label);
        }

        private static Border MetricCard(string title, string value, string note, Brush color)
        {
            StackPanel box=new StackPanel();
            box.Children.Add(PluginTheme.Label(title,12,true));
            TextBlock text=PluginTheme.Label(value,17);
            text.FontWeight=FontWeights.SemiBold; text.Foreground=color ?? PluginTheme.Foreground;
            text.Margin=new Thickness(0,5,0,4); box.Children.Add(text);
            box.Children.Add(PluginTheme.Label(note,11,true));
            Border card=ReportCard(box); card.Margin=new Thickness(0,0,8,8);
            return card;
        }

        private static void DiagnosticRow(StackPanel parent, string label, string detail, Brush color)
        {
            Grid row=new Grid { Margin=new Thickness(0,3,0,7) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(1,GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(1,GridUnitType.Star) });
            TextBlock name=PluginTheme.Label(label,13,true); name.Margin=new Thickness(0,0,12,0);
            TextBlock value=PluginTheme.Label(detail,13);
            value.Foreground=color ?? PluginTheme.Foreground;
            Grid.SetColumn(value,1); row.Children.Add(name); row.Children.Add(value); parent.Children.Add(row);
        }

        // A single technical-details card, using the flat disclosure rows of core Settings.
        private static void DiagnosticDisclosure(Panel parent, string id, string title, FrameworkElement details, bool separator)
        {
            StackPanel row=new StackPanel();
            if(separator) row.Children.Add(new Border {Height=1,Background=PluginTheme.BorderColor});
            Button toggle=PluginTheme.DisclosureButton();
            toggle.Tag="reportSection-"+id;
            System.Windows.Automation.AutomationProperties.SetAutomationId(toggle,"diagnostic-section-"+id);
            System.Windows.Automation.AutomationProperties.SetName(toggle,title);
            StackPanel caption=new StackPanel {Orientation=Orientation.Horizontal};
            TextBlock arrow=PluginTheme.Label("",16,true);
            arrow.Width=20;arrow.VerticalAlignment=VerticalAlignment.Center;
            TextBlock label=PluginTheme.Label(title,13);
            label.FontWeight=FontWeights.SemiBold;label.VerticalAlignment=VerticalAlignment.Center;
            caption.Children.Add(arrow);caption.Children.Add(label);toggle.Content=caption;
            Action update=delegate
            {
                bool expanded=expandedReportSections.Contains(id);
                arrow.Text=expanded ? "⌄" : "›";
                details.Visibility=expanded ? Visibility.Visible : Visibility.Collapsed;
                System.Windows.Automation.AutomationProperties.SetItemStatus(toggle,expanded ? "Expanded" : "Collapsed");
            };
            toggle.Click+=delegate
            {
                if(!expandedReportSections.Remove(id)) expandedReportSections.Add(id);
                update();
            };
            row.Children.Add(toggle);row.Children.Add(details);parent.Children.Add(row);
            update();
        }

        private static void DiagnosticSection(Panel parent,string id,string title,string body,TextBox full)
        {
            TextBox details=full ?? PluginTheme.Report();
            if(full==null){details.Text=body ?? "";details.MaxHeight=260;}
            details.Margin=new Thickness(20,0,0,8);
            DiagnosticDisclosure(parent,id,title,details,parent.Children.Count>0);
        }

        private static void ClearDiagnosticReport(string message)
        {
            displayedReport=null;
            if (reportLayout==null) return;
            reportLayout.Children.Clear();
            reportLayout.Children.Add(ReportCard(PluginTheme.Label(message,14,true)));
            reportBox.Text="";
            copyReportButton.IsEnabled=false;
        }

        private static void RenderDiagnosticReport(ReportSnapshot snapshot)
        {
            if (reportLayout==null || snapshot==null || snapshot.Local==null) return;
            displayedReport=snapshot;
            // Clear the visual tree and detach the reusable full-report text box
            // from its former parent before reconstructing the expanded sections.
            Panel oldParent=reportBox.Parent as Panel;
            if(oldParent!=null) oldParent.Children.Remove(reportBox);
            reportLayout.Children.Clear();
            NetworkProbes.LocalDiagnostics local=snapshot.Local;
            int total=0, reachable=0, https=0;
            if (snapshot.Probes!=null)
            {
                total=snapshot.Probes.Length;
                foreach (NetworkChecks.DiagnosticProbe probe in snapshot.Probes)
                { if(probe.Available) reachable++; if(probe.HttpsAvailable) https++; }
            }
            else if(snapshot.Connectivity!=null)
            {
                total=2;
                if((snapshot.Connectivity.DirectHttps??"").StartsWith("доступен",StringComparison.Ordinal)) reachable++;
                if((snapshot.Connectivity.SystemHttps??"").StartsWith("доступен",StringComparison.Ordinal)) reachable++;
                https=reachable;
            }
            string headline=reachable==0 ? "Доступность не подтверждена" :
                reachable<total ? "Часть проверок успешна" :
                https==total ? "Проверенные HTTPS-адреса доступны" :
                "Проверенные адреса отвечают";
            StackPanel summary=new StackPanel();
            TextBlock headlineLabel=PluginTheme.Label(headline,18);
            headlineLabel.FontWeight=FontWeights.SemiBold;
            headlineLabel.Foreground=reachable==total && total>0 ? ReportGood : ReportWarn;
            summary.Children.Add(headlineLabel);
            summary.Children.Add(PluginTheme.Label("Проверены только указанные адреса и протоколы. Выбор маршрута не подтверждает работу VPN.",12,true));
            summary.Children.Add(PluginTheme.Label("Последняя проверка: "+local.Checked.ToString("g"),11,true));
            reportLayout.Children.Add(ReportCard(summary));

            UniformGrid metrics=new UniformGrid { Columns=2 };
            metrics.Children.Add(MetricCard("Доступность",reachable+" из "+total+" проверок",
                https>0 ? "HTTPS подтверждён: "+https : "HTTPS не подтверждён",
                reachable==total && total>0 ? ReportGood : ReportWarn));
            metrics.Children.Add(MetricCard("VPN / TUN", settings.VpnEnabled ? local.VpnStatus ?? "Нет данных" : "Модуль выключен",
                "Выбор Windows для проверенных IPv4-адресов", null));
            if(settings.ShowExitCountry)
            {
                bool stale=exitLocation!=null && (exitFailed || DateTime.Now-exitLastSuccess>TimeSpan.FromSeconds(75));
                metrics.Children.Add(MetricCard("Страна выхода",ExitIndicator(),"По измеренному маршруту Cloudflare",stale||exitLocation==null?ReportWarn:null));
                metrics.Children.Add(MetricCard("Публичный IP",exitLocation==null?"Нет данных":exitLocation.Address,
                    exitLocation==null?"Нет успешной проверки":
                    (stale?"Не подтверждён · ":"Проверено · ")+exitLastSuccess.ToString("g"),stale?ReportWarn:null));
            }
            reportLayout.Children.Add(metrics);
            ReportHeading("Доступность адресов");
            StackPanel checks=new StackPanel();
            if(snapshot.Probes!=null) foreach(NetworkChecks.DiagnosticProbe probe in snapshot.Probes)
                DiagnosticRow(checks,probe.Address+" · "+probe.Protocol,probe.Detail,
                    probe.HttpsAvailable?ReportGood:probe.Available?PluginTheme.Foreground:ReportWarn);
            else if(snapshot.Connectivity!=null)
            {
                DiagnosticRow(checks,"DNS ya.ru",snapshot.Connectivity.Dns,null);
                DiagnosticRow(checks,"HTTPS напрямую",snapshot.Connectivity.DirectHttps,null);
                DiagnosticRow(checks,"HTTPS через системный прокси",snapshot.Connectivity.SystemHttps,null);
            }
            reportLayout.Children.Add(ReportCard(checks));
            ReportHeading("Подключение");
            StackPanel connection=new StackPanel();
            DiagnosticRow(connection,"Маршрут к 1.1.1.1",NetworkChecks.CompactRoute(local.Route),null);
            if(settings.VpnEnabled) DiagnosticRow(connection,"VPN / TUN",local.VpnStatus??"Нет данных",null);
            DiagnosticRow(connection,"Ручной прокси Windows",local.ProxySettings==null?"Нет данных":
                local.ProxySettings.Enabled?"Включён":"Выключен",null);
            if(local.ProxySettings!=null) DiagnosticRow(connection,"PAC-скрипт",
                String.IsNullOrWhiteSpace(local.ProxySettings.AutoConfigUrl)?"Не указан":"Указан",null);
            reportLayout.Children.Add(ReportCard(connection));
            StackPanel technical=new StackPanel();
            StackPanel sections=new StackPanel {Margin=new Thickness(20,0,0,0)};
            DiagnosticSection(sections,"interfaces","Сетевые интерфейсы",local.Interfaces,null);
            DiagnosticSection(sections,"dns","DNS-серверы",local.Dns,null);
            DiagnosticSection(sections,"proxy","Прокси",local.Proxy+"\nWinHTTP, PAC и браузерные расширения могут использовать другие настройки прокси.",null);
            DiagnosticSection(sections,"routes","Маршруты IPv4",local.Route+"\n"+(local.Routes??"Таблица выбранных VPN-адаптеров не проверялась."),null);
            if(settings.VpnEnabled) DiagnosticSection(sections,"vpn","VPN / TUN",local.Vpn,null);
            string exit=settings.ShowExitCountry?ExitReport():"";
            if(settings.ShowExitCountry) DiagnosticSection(sections,"country","Определение страны выхода",exit,null);
            reportBox.Text=snapshot.ChecksReport+Environment.NewLine+Environment.NewLine+local.ToReport()+
                (String.IsNullOrEmpty(exit)?"":Environment.NewLine+Environment.NewLine+exit);
            DiagnosticSection(sections,"full","Полный текст отчёта",null,reportBox);
            DiagnosticDisclosure(technical,"technical","Технические подробности",sections,false);
            reportLayout.Children.Add(new Border {Child=technical,Background=PluginTheme.Background,
                BorderBrush=PluginTheme.BorderColor,BorderThickness=new Thickness(1),
                CornerRadius=new CornerRadius(9),Padding=new Thickness(12,2,12,2),
                Margin=new Thickness(0,8,0,8)});
            copyReportButton.IsEnabled=true;
        }

        private static void OpenReport()
        {
            if (reportWindow != null) { Activate(reportWindow); return; }
            Window form = new Window { Title = "AppShelf — Диагностика сети", Width = 790, Height = 720,
                MinWidth = 520, MinHeight = 400, WindowStartupLocation = WindowStartupLocation.CenterScreen };
            PluginTheme.Prepare(form);
            DockPanel root = new DockPanel { Margin = new Thickness(18) }; form.Content = root;
            StackPanel header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            TextBlock heading = PluginTheme.Label("Диагностика сети", 22);
            heading.FontWeight = FontWeights.SemiBold; header.Children.Add(heading);
            TextBlock hint = PluginTheme.Label("Проверки соединения, DNS, прокси и маршрутов Windows.", 13, true);
            hint.Margin = new Thickness(0, 6, 0, 0); header.Children.Add(hint);
            DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);
            WrapPanel commands = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            DockPanel.SetDock(commands, Dock.Bottom); root.Children.Add(commands);
            Button refresh = PluginTheme.Button("Обновить", true); refresh.Tag="reportRefresh";
            System.Windows.Automation.AutomationProperties.SetAutomationId(refresh,"diagnostic-refresh");
            Button copy = PluginTheme.Button("Скопировать полный отчёт"); copy.Tag="reportCopy"; copy.IsEnabled=false;
            System.Windows.Automation.AutomationProperties.SetAutomationId(copy,"diagnostic-copy");
            Button config = PluginTheme.Button("Настройки");
            TextBox report = PluginTheme.Report(); report.MaxHeight=280; report.Tag="reportFullText";
            System.Windows.Automation.AutomationProperties.SetAutomationId(report,"diagnostic-full-text");
            commands.Children.Add(refresh); commands.Children.Add(copy); commands.Children.Add(config);
            AddRecoveryControls(form, commands, config);
            StackPanel layout=new StackPanel();
            ScrollViewer scroll=new ScrollViewer { Content=layout, VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled };
            scroll.ClipToBounds=true;
            System.Windows.Automation.AutomationProperties.SetAutomationId(scroll,"diagnostic-scroll");
            root.Children.Add(scroll);
            refresh.Click += delegate { RefreshReport(); };
            copy.Click += delegate { try { if (copy.IsEnabled && report.Text.Length != 0) Clipboard.SetText(report.Text); } catch (Exception ex) { MessageBox.Show(form, ex.Message, "Сеть", MessageBoxButton.OK, MessageBoxImage.Error); } };
            config.Click += delegate { OpenSettings(); };
            form.Closing += delegate(object sender, System.ComponentModel.CancelEventArgs args) { if (recoveryBusy) args.Cancel = true; };
            form.Closed += delegate { if (reportWindow == form) { reportWindow = null; reportBox = null; refreshButton = null; copyReportButton=null; reportLayout=null; displayedReport=null; expandedReportSections.Clear(); } };
            reportWindow = form; reportBox = report; refreshButton = refresh; copyReportButton=copy; reportLayout=layout;
            ClearDiagnosticReport("Проверяем…");
            form.Show(); RefreshReport();
        }

        private static async void RefreshReport()
        {
            if (reportPending || recoveryBusy || reportBox == null) return;
            reportPending = true;
            UpdateRecoveryControls();
            int version = generation;
            NetworkSettings captured = settings;
            TextBox target = reportBox;
            Button button = refreshButton;
            button.IsEnabled = false;
            ClearDiagnosticReport("Проверяем…");
            if(captured.ShowExitCountry) RefreshExitLocation();
            try
            {
                Task<NetworkProbes.LocalDiagnostics> local=Task.Run(delegate { return NetworkProbes.ReadLocalDiagnostics(captured); });
                ReportSnapshot snapshot=new ReportSnapshot();
                if (String.IsNullOrWhiteSpace(captured.NetworkCheck1Mode) && String.IsNullOrWhiteSpace(captured.NetworkCheck2Mode))
                {
                    snapshot.Connectivity=await NetworkProbes.CheckConnectivityAsync();
                    snapshot.ChecksReport=snapshot.Connectivity.ToReport();
                }
                else
                {
                    Task<NetworkChecks.DiagnosticProbe> a=NetworkChecks.CheckTargetAsync(NetworkChecks.Resolve(captured,1),1);
                    Task<NetworkChecks.DiagnosticProbe> b=NetworkChecks.CheckTargetAsync(NetworkChecks.Resolve(captured,2),2);
                    await Task.WhenAll(a,b);
                    snapshot.Probes=new[]{a.Result,b.Result};
                    snapshot.ChecksReport="Проверки пользовательских адресов (не оценка всего интернета):"+
                        Environment.NewLine+a.Result.Report+Environment.NewLine+b.Result.Report;
                }
                snapshot.Local=await local;
                if (version == generation && target == reportBox) RenderDiagnosticReport(snapshot);
            }
            catch (Exception ex)
            { if (target == reportBox && version == generation) ClearDiagnosticReport("Ошибка диагностики: " + ex.Message); }
            finally
            {
                reportPending = false;
                if (button == refreshButton) button.IsEnabled = true;
                UpdateRecoveryControls();
                if (reportBox != null && reportBox != target) RefreshReport();
            }
        }

        private static void AddTarget(StackPanel layout, int index, string savedMode, string savedTarget,
            out ComboBox mode, out TextBox address)
        {
            TextBlock title = PluginTheme.Label("Проверка " + index, 14);
            title.FontWeight = FontWeights.SemiBold; title.Margin = new Thickness(0, 12, 0, 6);
            layout.Children.Add(title);
            ComboBox list = new ComboBox { MinHeight = 34, Margin = new Thickness(0, 0, 0, 8),
                Tag = "mode" + index };
            System.Windows.Automation.AutomationProperties.SetName(list, "Режим проверки " + index);
            foreach (string name in new[] { "По умолчанию — ICMP + HTTPS", "ICMP — ping узла",
                "HTTPS — проверка сайта", "TCP — подключение к порту" }) list.Items.Add(name);
            string selected = savedMode ?? "default";
            list.SelectedIndex = selected == "icmp" ? 1 : selected == "https" ? 2 : selected == "tcp" ? 3 : 0;
            TextBox input = new TextBox { MinHeight = 34, Tag = "target" + index,
                Text = list.SelectedIndex == 0 ? NetworkChecks.DefaultHost(index) : savedTarget ?? "",
                IsEnabled = list.SelectedIndex != 0, VerticalContentAlignment = VerticalAlignment.Center };
            System.Windows.Automation.AutomationProperties.SetName(input, "Адрес проверки " + index);
            list.SelectionChanged += delegate
            {
                string host = NetworkChecks.DefaultHost(index);
                input.IsEnabled = list.SelectedIndex != 0;
                if (list.SelectedIndex == 0) input.Text = host;
                else if (String.IsNullOrWhiteSpace(input.Text) || input.Text == host)
                    input.Text = list.SelectedIndex == 2 ? (index == 1 ? "https://1.1.1.1/cdn-cgi/trace" : "https://ya.ru/") :
                        list.SelectedIndex == 3 ? host + ":443" : host;
            };
            layout.Children.Add(list); layout.Children.Add(input);
            mode = list; address = input;
        }

        private static string Mode(ComboBox box)
        { return box.SelectedIndex == 1 ? "icmp" : box.SelectedIndex == 2 ? "https" : box.SelectedIndex == 3 ? "tcp" : null; }

        private static void OpenSettings()
        {
            if (recoveryBusy) return;
            if (settingsWindow != null) { Activate(settingsWindow); return; }
            Window form = new Window { Title = "AppShelf — Настройки сети", Width = 640, Height = 620,
                MinWidth = 460, MinHeight = 320, WindowStartupLocation = WindowStartupLocation.CenterScreen };
            PluginTheme.Prepare(form);
            DockPanel root = new DockPanel { Margin = new Thickness(22) }; form.Content = root;
            StackPanel header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            TextBlock heading = PluginTheme.Label("Настройки сети", 22);
            heading.FontWeight = FontWeights.SemiBold; header.Children.Add(heading);
            DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);
            StackPanel buttons = new StackPanel { Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            DockPanel.SetDock(buttons, Dock.Bottom); root.Children.Add(buttons);
            Button save = PluginTheme.Button("Сохранить", true); save.Tag = "save";
            Button cancel = PluginTheme.Button("Отмена"); cancel.Click += delegate { form.Close(); };
            buttons.Children.Add(save); buttons.Children.Add(cancel);
            StackPanel layout = new StackPanel();
            ScrollViewer scroll = new ScrollViewer { Content = layout, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            root.Children.Add(scroll);
            CheckBox enabled = new CheckBox { Content = "Фоновые сетевые проверки", IsChecked = settings.ShowNetwork, Tag = "enabled" };
            layout.Children.Add(enabled);
            CheckBox country = new CheckBox { Content = new TextBlock { Text = ExitText("Показывать страну выхода (эксперимент)", "Show exit country (experimental)"), TextWrapping = TextWrapping.Wrap }, IsChecked = settings.ShowExitCountry, Tag = "exitCountry", Margin = new Thickness(0, 12, 0, 4) };
            layout.Children.Add(country);
            layout.Children.Add(PluginTheme.Label(ExitText("Запрос к Cloudflare раз в минуту передаёт ваш внешний IP. Страна определяется для этого запроса, а не для всех сайтов.", "A request to Cloudflare once a minute exposes your public IP. The country applies to this request, not all sites."), 12, true));
            ComboBox one,two; TextBox first,second;
            AddTarget(layout,1,settings.NetworkCheck1Mode,settings.NetworkCheck1Target,out one,out first);
            AddTarget(layout,2,settings.NetworkCheck2Mode,settings.NetworkCheck2Target,out two,out second);
            VpnSettingsPanel vpn = new VpnSettingsPanel(settings);
            layout.Children.Add(vpn.Content);
            save.Click += delegate
            {
                try
                {
                    NetworkSettings next = new NetworkSettings { ShowNetwork = enabled.IsChecked == true, ShowExitCountry = country.IsChecked == true,
                        NetworkCheck1Mode = Mode(one), NetworkCheck2Mode = Mode(two) };
                    next.NetworkCheck1Target = next.NetworkCheck1Mode == null ? null : first.Text.Trim();
                    next.NetworkCheck2Target = next.NetworkCheck2Mode == null ? null : second.Text.Trim();
                    vpn.Apply(next);
                    next.Save(dataDirectory);
                    settings = next; generation++; ResetResults(); UpdateMonitor(); UpdateExitMonitor();
                    if (reportBox != null) ClearDiagnosticReport("Настройки изменились. Повторите проверку.");
                    UpdateRecoveryControls();
                    form.Close();
                }
                catch (Exception ex) { MessageBox.Show(form, ex.Message, "Настройки сети", MessageBoxButton.OK, MessageBoxImage.Warning); }
            };
            form.Closed += delegate { if (settingsWindow == form) settingsWindow = null; };
            settingsWindow = form; form.Show();
        }
    }
}
