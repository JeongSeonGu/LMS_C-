using System;
using System.Threading.Tasks;
using LmsAgent.Configuration;
using LmsAgent.Networking;
using Timer = System.Windows.Forms.Timer;

namespace LmsAgent.Services;

/// <summary>
/// 환경설정 &gt; 출력의 "나의 일간 일정" 자동 출력을 담당합니다.
/// 평일 하루 중 첫 로그인(수동 로그인·자동 로그인 모두) 시점에, 그날 아직 인쇄하지
/// 않았다면 곧바로 1회 인쇄합니다(<see cref="RefreshNow"/>). 5분 간격 타이머는 로그인
/// 직후 담당업무 정보가 아직 안 채워졌거나 네트워크가 잠깐 불안정했던 경우를 위한
/// 보조 재시도일 뿐입니다.
/// </summary>
public sealed class AutoPrintService : IDisposable
{
    private readonly WorkSupportApiClient _api;
    private readonly SessionManager _session;
    private readonly AppSettings _settings;
    private readonly Timer _timer;

    public AutoPrintService(WorkSupportApiClient api, SessionManager session, AppSettings settings)
    {
        _api = api;
        _session = session;
        _settings = settings;
        _timer = new Timer { Interval = (int)TimeSpan.FromMinutes(5).TotalMilliseconds };
        _timer.Tick += async (_, _) => await CheckAsync();
    }

    public void Start()
    {
        _timer.Start();
        _ = CheckAsync();
    }

    public void Stop() => _timer.Stop();

    /// <summary>로그인에 성공한 직후(수동·자동 로그인 모두) 호출해, 5분 타이머를 기다리지
    /// 않고 곧바로 오늘 첫 인쇄 여부를 확인합니다 — "하루에 첫 로그인을 했을 때 출력"
    /// 요구사항의 핵심. 예전에는 로그인 이벤트와 무관하게 08:30~10:00라는 고정된
    /// 시간대에만 인쇄했는데, 실제 로그인 시각이 그 창을 벗어나면(일찍 출근하거나
    /// 늦게 로그인하는 등) 그날은 그대로 인쇄가 안 됐다.</summary>
    public void RefreshNow() => _ = CheckAsync();

    private async Task CheckAsync()
    {
        if (!_settings.PrintDailyScheduleEnabled) return;
        if (!_session.IsLoggedIn) return;

        var now = DateTime.Now;
        var todayKey = now.ToString("yyyy-MM-dd");
        if (_settings.LastAutoPrintDate == todayKey) return;

        if (now.DayOfWeek == DayOfWeek.Saturday || now.DayOfWeek == DayOfWeek.Sunday) return;

        try
        {
            var printed = await PrintingService.PrintTodayScheduleAsync(_api, _session, _settings);
            if (printed)
            {
                _settings.LastAutoPrintDate = todayKey;
                SettingsStore.Save(_settings);
            }
        }
        catch
        {
            // 인쇄 실패 시 LastAutoPrintDate를 갱신하지 않아 다음 주기에 다시 시도합니다.
        }
    }

    public void Dispose() => _timer.Dispose();
}
