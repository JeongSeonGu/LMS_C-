using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using LmsAgent.Configuration;
using LmsAgent.Forms;
using Timer = System.Windows.Forms.Timer;

namespace LmsAgent.Services;

/// <summary>
/// 환경설정 &gt; 차시에서 계산된 쉬는 시간에 맞춰 전자칠판 페이지를 자동으로 열고 닫습니다.
/// 환경설정 &gt; 일반의 "쉬는 시간 전자칠판 페이지 활성화"가 켜져 있어야 동작하며,
/// "쉬는 시간 종료안내"가 켜져 있으면 쉬는 시간이 끝나기 2분 전에 카운트다운을 보여줍니다.
///
/// 예전에는 구식 IE 기반 WebBrowser 컨트롤을 창 하나에 심어 화면 크기에 맞춘 "가짜
/// 전체화면"으로 보여줬는데, 최신 웹페이지 렌더링이 떨어지고 실제 브라우저의 F11
/// 전체화면과도 느낌이 달랐다. 지금은 Microsoft Edge를 "--kiosk" 모드로 직접 실행해서
/// 실제 브라우저 창이 진짜 전체화면(F11과 동일한 상태)으로 뜨도록 한다.
/// </summary>
public sealed class BreakBoardService : IDisposable
{
    private static readonly TimeSpan CountdownLeadTime = TimeSpan.FromMinutes(2);

    private readonly AppSettings _settings;
    private readonly Timer _timer;

    private Process? _browserProcess;
    private string? _shownUrl;
    private BreakCountdownForm? _countdown;
    private (TimeOnly Start, TimeOnly End)? _currentBreak;
    private bool _countdownShownForCurrentBreak;

    public BreakBoardService(AppSettings settings)
    {
        _settings = settings;
        _timer = new Timer { Interval = 15_000 };
        _timer.Tick += (_, _) => Tick();
    }

    public void Start()
    {
        _timer.Start();
        Tick();
    }

    public void Stop()
    {
        _timer.Stop();
        HideAll();
    }

    private void HideAll()
    {
        CloseBrowser();
        _countdown?.HideCountdown();
        _currentBreak = null;
    }

    private void Tick()
    {
        if (!_settings.BreakBoardEnabled
            || string.IsNullOrWhiteSpace(_settings.SmartBoardPageUrl)
            || _settings.Periods.Count == 0)
        {
            HideAll();
            return;
        }

        var now = TimeOnly.FromDateTime(DateTime.Now);
        var activeBreak = PeriodScheduleHelper.FindCurrentBreak(_settings.Periods, now);

        if (activeBreak is null)
        {
            HideAll();
            return;
        }

        if (_currentBreak != activeBreak)
        {
            _currentBreak = activeBreak;
            _countdownShownForCurrentBreak = false;
        }

        EnsureBrowserShown(_settings.SmartBoardPageUrl!, DisplayHelper.ResolveScreen(_settings.BreakBoardMonitorIndex));

        if (_settings.BreakEndCountdownEnabled && !_countdownShownForCurrentBreak)
        {
            var breakEndAt = DateTime.Today + activeBreak.Value.End.ToTimeSpan();
            var remaining = breakEndAt - DateTime.Now;

            if (remaining > TimeSpan.Zero && remaining <= CountdownLeadTime)
            {
                _countdownShownForCurrentBreak = true;
                _countdown ??= new BreakCountdownForm();
                _countdown.ShowCountdown(DisplayHelper.ResolveScreen(_settings.BreakBoardMonitorIndex), breakEndAt);
            }
        }
    }

    /// <summary>이미 같은 주소로 떠 있으면(15초마다 Tick이 다시 호출되므로) 그대로 두고,
    /// 꺼져 있거나(쉬는 시간이 막 시작했거나) 주소가 바뀌었으면 Edge를 kiosk 모드로 새로
    /// 띄운다. kiosk 모드는 사용자가 Alt+F4/Esc로 쉽게 빠져나가지 못하므로, 쉬는 시간이
    /// 끝나면 이 서비스가 직접 프로세스를 종료시켜 준다(<see cref="CloseBrowser"/>).</summary>
    private void EnsureBrowserShown(string url, Screen screen)
    {
        if (_browserProcess is { HasExited: false } && _shownUrl == url)
        {
            return;
        }

        CloseBrowser();

        var exePath = ResolveEdgePath();
        if (exePath is null)
        {
            RealtimeLog.Write("[전자칠판] Microsoft Edge 실행 파일을 찾을 수 없어 전자칠판 페이지를 열 수 없습니다.");
            return;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("--kiosk");
        startInfo.ArgumentList.Add(url);
        startInfo.ArgumentList.Add("--edge-kiosk-type=fullscreen");
        startInfo.ArgumentList.Add($"--window-position={screen.Bounds.X},{screen.Bounds.Y}");
        startInfo.ArgumentList.Add($"--window-size={screen.Bounds.Width},{screen.Bounds.Height}");
        startInfo.ArgumentList.Add("--no-first-run");
        // 매번 새 프로필 세션처럼 열리면 "이전 세션 복원" 팝업 등이 kiosk 모드를 방해할
        // 수 있어, 이 기능 전용의 별도 사용자 데이터 폴더를 지정해 깨끗한 상태로 띄운다.
        var profileDir = Path.Combine(Path.GetTempPath(), "LmsAgentBreakBoardProfile");
        startInfo.ArgumentList.Add($"--user-data-dir={profileDir}");

        try
        {
            _browserProcess = Process.Start(startInfo);
            _shownUrl = url;
        }
        catch (Exception ex)
        {
            RealtimeLog.Write($"[전자칠판] 전자칠판 페이지를 여는 중 오류: {ex.Message}");
            _browserProcess = null;
            _shownUrl = null;
        }
    }

    private void CloseBrowser()
    {
        if (_browserProcess is null)
        {
            return;
        }

        try
        {
            if (!_browserProcess.HasExited)
            {
                _browserProcess.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 이미 종료됐거나 접근할 수 없으면 조용히 넘어간다.
        }
        finally
        {
            _browserProcess.Dispose();
            _browserProcess = null;
            _shownUrl = null;
        }
    }

    /// <summary>레지스트리의 App Paths 항목으로 Edge 설치 위치를 찾는다(프로그램 설치 경로가
    /// 32/64비트 Program Files 중 어디인지 직접 추측하지 않아도 되는 표준적인 방법). 혹시
    /// 레지스트리에 없으면 흔한 설치 경로 몇 곳을 그대로 확인한다.</summary>
    private static string? ResolveEdgePath()
    {
        try
        {
            if (Registry.GetValue(
                    @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe",
                    null, null) is string registryPath && File.Exists(registryPath))
            {
                return registryPath;
            }
        }
        catch
        {
            // 레지스트리 접근 실패는 무시하고 아래 고정 경로들을 시도한다.
        }

        foreach (var candidate in new[]
        {
            Environment.ExpandEnvironmentVariables(@"%ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe"),
            Environment.ExpandEnvironmentVariables(@"%ProgramFiles%\Microsoft\Edge\Application\msedge.exe"),
            Environment.ExpandEnvironmentVariables(@"%LocalAppData%\Microsoft\Edge\Application\msedge.exe"),
        })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    public void Dispose()
    {
        _timer.Dispose();
        CloseBrowser();
        _countdown?.Dispose();
    }
}
