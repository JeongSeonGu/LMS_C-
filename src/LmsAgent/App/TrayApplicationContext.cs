using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using LmsAgent.Configuration;
using LmsAgent.Forms;
using LmsAgent.Models.Realtime;
using LmsAgent.Networking;
using LmsAgent.Services;

namespace LmsAgent.App;

/// <summary>
/// 프로그램은 별도의 메인 창 없이 트레이 아이콘으로만 상주합니다(실행 후 최소화 개념).
/// 트레이 아이콘의 컨텍스트 메뉴가 프로그램의 기본 메뉴 구성입니다:
///   학사 일정 &gt; 일정 등록 / 일정 목록
///   사용자 정보 &gt; 로그인 / 정보 수정
///   환경설정 / 업데이트 확인 / 종료
/// </summary>
public sealed class TrayApplicationContext : ApplicationContext
{
    private readonly AppSettings _settings;
    private readonly SessionManager _session = new();
    private readonly WebSocketClientService _wsClient;
    private readonly WorkSupportApiClient _api;
    private readonly DutyNotificationService _dutyService;
    private readonly ScheduleOverlayService _scheduleOverlayService;
    private readonly AutoPrintService _autoPrintService;
    private readonly LicenseGuardService _licenseGuardService;
    private readonly BreakBoardService _breakBoardService;
    private readonly ScheduleReminderService _scheduleReminderService;
    private readonly WorkJournalService _workJournalService;
    private readonly MyDutyChangeService _myDutyChangeService;
    private readonly SessionWatcherService _sessionWatcherService;
    private readonly PersonalScheduleStore _personalScheduleStore;
    private readonly GlobalHotkeyService _hotkeyService = new();
    private readonly NotifyIcon _trayIcon;

    // 왼쪽 클릭으로 여는 flat 창 — 이미 떠 있으면 새로 만들지 않고 앞으로 가져오기 위해 보관.
    private TrayControlPanelForm? _trayControlPanel;

    // NotifyIcon.BalloonTipClicked는 풍선을 띄운 모든 곳(일정 알림/담당업무 변경 알림/공지
    // 토스트)이 공유하는 단 하나의 이벤트라서, "다음 풍선 클릭 시 열 링크"를 필드 하나로
    // 추적한다 — 공지 토스트가 아닌 다른 풍선을 띄울 때는 반드시 null로 비워서, 방금 뜬
    // 무관한 풍선을 클릭했는데 예전 공지 링크가 열리는 일이 없도록 한다.
    private string? _pendingNoticeLink;

    // "학사달력보기"/"관리자 복무상황 보기" 단축키 토글용 인스턴스(트레이 메뉴의 모달 흐름과는 별개).
    private ScheduleListForm? _scheduleHotkeyForm;
    private DutyRegisterForm? _dutyHotkeyForm;

    private readonly ToolStripMenuItem _connectionStatusItem;
    private readonly ToolStripMenuItem _licenseStatusItem;

    // 연결 상태/라이센스 상태 항목은 Enabled=false(클릭 방지용)라서 ToolStripProfessionalRenderer가
    // 기본적으로 회색으로만 그린다. RenderItemText에서 이 색으로 직접 덮어써서
    // 연결됨(초록)/연결 끊김(빨강), 인증됨(초록)/인증 실패(빨강)이 눈에 띄도록 한다.
    private Color _connectionStatusColor = UiTheme.TextSecondary;
    private Color _licenseStatusColor = UiTheme.TextSecondary;
    private readonly ToolStripMenuItem _loginItem;
    private readonly ToolStripMenuItem _userInfoItem;

    // 백그라운드 스레드에서 발생하는 이벤트를 UI 스레드로 안전하게 전달하기 위한 숨김 핸들 소유자.
    private readonly Form _uiThreadHandle = new();

    public TrayApplicationContext(AppSettings settings)
    {
        _settings = settings;

        // 핸들을 강제로 생성해 Invoke/BeginInvoke가 즉시 동작하도록 합니다. 창은 표시하지 않습니다.
        _ = _uiThreadHandle.Handle;

        _api = new WorkSupportApiClient(_settings.ServerUrl, _settings.ApiBaseUrlOverride);

        _wsClient = new WebSocketClientService(_api, _settings);
        _wsClient.StateChanged += OnConnectionStateChanged;
        _wsClient.ScopeChanged += OnRealtimeScopeChanged;
        _wsClient.DomainEventReceived += OnDomainEventReceived;
        _wsClient.LogMessage += RealtimeLog.Write;

        _dutyService = new DutyNotificationService(_api, _settings);
        _scheduleOverlayService = new ScheduleOverlayService(_api, _session, _settings);
        _autoPrintService = new AutoPrintService(_api, _session, _settings);
        _licenseGuardService = new LicenseGuardService(_api, _settings);
        _breakBoardService = new BreakBoardService(_settings);
        _scheduleReminderService = new ScheduleReminderService(_api, _session, _settings);
        _personalScheduleStore = new PersonalScheduleStore(_settings);
        _workJournalService = new WorkJournalService(_api, _session, _settings, _personalScheduleStore);
        _myDutyChangeService = new MyDutyChangeService(_api, _session);
        _sessionWatcherService = new SessionWatcherService(_api, _session);

        _session.SessionChanged += OnSessionChanged;
        _session.ScheduleChanged += OnScheduleChanged;
        _licenseGuardService.StatusChanged += OnLicenseStatusChanged;
        _scheduleReminderService.ReminderRaised += OnScheduleReminderRaised;
        _myDutyChangeService.Notify += OnMyDutyChangeNotify;

        var menu = new ContextMenuStrip { Renderer = UiTheme.CreateMenuRenderer(), Font = UiTheme.BaseFont };
        menu.Renderer.RenderItemText += (_, e) =>
        {
            if (ReferenceEquals(e.Item, _connectionStatusItem))
            {
                e.TextColor = _connectionStatusColor;
            }
            else if (ReferenceEquals(e.Item, _licenseStatusItem))
            {
                e.TextColor = _licenseStatusColor;
            }
        };

        _connectionStatusItem = new ToolStripMenuItem("연결 상태: 연결 중...") { Enabled = false };
        menu.Items.Add(_connectionStatusItem);

        _licenseStatusItem = new ToolStripMenuItem("라이센스: 확인 전")
        {
            Enabled = false,
            Image = UiTheme.CreateStatusIcon(UiTheme.TextSecondary, null),
        };
        menu.Items.Add(_licenseStatusItem);

        // 순서는 좌클릭 시 뜨는 TrayControlPanelForm의 사이드바에도 그대로 반영된다
        // (그 창은 이 menu.Items를 순서 그대로 훑어 사이드바 버튼을 만든다) — 사용자가
        // 준 참고 이미지 순서: 교무업무 페이지 → 기본정보 → 학사 일정 → 사용자 정보 →
        // 업데이트 확인 → 실시간 연동 로그 열기 → 환경설정 → 종료.
        menu.Items.Add(new ToolStripMenuItem("교무업무 페이지", null, OnWorkSupportPageClicked));
        menu.Items.Add(new ToolStripSeparator());

        var basicInfoMenu = new ToolStripMenuItem("기본정보");
        basicInfoMenu.DropDownItems.Add(new ToolStripMenuItem("요청사항", null, OnRequestsClicked));
        basicInfoMenu.DropDownItems.Add(new ToolStripMenuItem("학교기본정보", null, OnSchoolInfoClicked));
        basicInfoMenu.DropDownItems.Add(new ToolStripMenuItem("공통계정", null, OnSharedAccountsClicked));
        basicInfoMenu.DropDownItems.Add(new ToolStripMenuItem("협의사항", null, OnMeetingsClicked));
        basicInfoMenu.DropDownItems.Add(new ToolStripMenuItem("길라잡이 조회", null, OnGuideDocsClicked));
        menu.Items.Add(basicInfoMenu);

        var scheduleMenu = new ToolStripMenuItem("학사 일정");
        scheduleMenu.DropDownItems.Add(new ToolStripMenuItem("일정 등록...", null, OnScheduleRegisterClicked));
        scheduleMenu.DropDownItems.Add(new ToolStripMenuItem("일정 목록...", null, OnScheduleListClicked));
        scheduleMenu.DropDownItems.Add(new ToolStripSeparator());
        scheduleMenu.DropDownItems.Add(new ToolStripMenuItem("복무등록...", null, OnDutyRegisterClicked));
        scheduleMenu.DropDownItems.Add(new ToolStripMenuItem("할일등록...", null, OnTodoRegisterClicked));
        menu.Items.Add(scheduleMenu);

        var userMenu = new ToolStripMenuItem("사용자 정보");
        _loginItem = new ToolStripMenuItem("로그인...", null, OnLoginClicked);
        _userInfoItem = new ToolStripMenuItem("정보 수정...", null, OnUserInfoClicked) { Enabled = false };
        userMenu.DropDownItems.Add(_loginItem);
        userMenu.DropDownItems.Add(_userInfoItem);
        userMenu.DropDownItems.Add(new ToolStripSeparator());
        // 개인일정은 서버/DB와 무관한 로컬 전용 기능이라 로그인 여부와 상관없이 항상 쓸 수 있다.
        userMenu.DropDownItems.Add(new ToolStripMenuItem("개인일정 등록...", null, OnPersonalScheduleClicked));
        menu.Items.Add(userMenu);

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("업데이트 확인...", null, OnCheckUpdateClicked));
        menu.Items.Add(new ToolStripMenuItem("실시간 연동 로그 열기...", null, OnOpenRealtimeLogClicked));
        menu.Items.Add(new ToolStripMenuItem("환경설정...", null, OnOptionsClicked));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("종료", null, OnExitClicked));

        _trayIcon = new NotifyIcon
        {
            Icon = AppIconProvider.Icon,
            Text = "LMS 연동 프로그램",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _trayIcon.DoubleClick += (_, _) => OnUserInfoClicked(null, EventArgs.Empty);
        _trayIcon.BalloonTipClicked += OnNoticeBalloonClicked;

        // 오른쪽 클릭은 기존 ContextMenuStrip(NotifyIcon이 자동으로 보여줌)을 그대로 쓰고,
        // 왼쪽 클릭은 같은 메뉴 항목들을 flat 스타일 창의 버튼 목록으로 다시 보여준다.
        // 이미 열려 있는 상태에서 또 클릭하면 새 창을 띄우는 대신 기존 창을 앞으로 가져온다.
        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left)
            {
                return;
            }

            OpenTrayControlPanel();
        };

        _wsClient.Start();
        _dutyService.Start();
        _autoPrintService.Start();
        _scheduleOverlayService.ApplySettings();
        _breakBoardService.Start();
        _scheduleReminderService.Start();
        _sessionWatcherService.Start();
        _workJournalService.ApplySettings();
        RegisterHotkeys();

        _ = TryAutoLoginAsync();
    }

    /// <summary>환경설정(로그인 창)에서 "Windows 시작 시 자동 로그인"을 켜둔 경우, 프로그램이
    /// 뜰 때(= Windows 시작 시 자동 실행이 함께 켜져 있다면 Windows 시작 시) 로그인 창을
    /// 띄우지 않고 저장해 둔 아이디·비밀번호로 곧바로 로그인한다. 비밀번호는 DPAPI로
    /// 암호화해 저장했으므로(<see cref="DeviceTokenProtector"/>), 다른 PC·계정으로 설정
    /// 파일만 복사된 경우에는 복호화가 실패해 조용히 건너뛴다 — 이 경우 사용자가 트레이
    /// 메뉴에서 평소처럼 수동으로 로그인하면 된다.</summary>
    private async Task TryAutoLoginAsync()
    {
        if (!_settings.AutoLoginEnabled || string.IsNullOrWhiteSpace(_settings.SavedLoginId))
        {
            return;
        }

        var password = DeviceTokenProtector.Unprotect(_settings.AutoLoginProtectedPassword);
        if (string.IsNullOrEmpty(password))
        {
            return;
        }

        try
        {
            var result = await _api.LoginAsync(_settings.SavedLoginId!, password);
            if (!result.Ok || result.Data?.User is null)
            {
                return; // 비밀번호가 바뀌는 등으로 실패하면 조용히 건너뛰고, 평소처럼 수동 로그인하게 둔다.
            }

            _session.SetSession(result.Data.User);
            await _session.RefreshDepartmentContextAsync(_api);
            RunPostLoginSideEffects();
        }
        catch
        {
            // 네트워크 오류 등 자동 로그인 실패는 조용히 무시한다.
        }
    }

    /// <summary>단축키 설정이 바뀔 때(환경설정 저장 시)마다 전부 해제 후 다시 등록합니다.</summary>
    private void RegisterHotkeys()
    {
        _hotkeyService.UnregisterAll();
        _hotkeyService.Register(_settings.ScheduleViewHotkey, ToggleScheduleListWindow);
        _hotkeyService.Register(_settings.DutyStatusViewHotkey, ToggleDutyStatusWindow);
        _hotkeyService.Register(_settings.TaskJournalViewHotkey, () => _workJournalService.ToggleVisible());
    }

    private void ToggleScheduleListWindow()
    {
        if (!_session.IsLoggedIn)
        {
            MessageBox.Show("먼저 로그인해주세요.", "학사 일정", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (_scheduleHotkeyForm is null || _scheduleHotkeyForm.IsDisposed)
        {
            _scheduleHotkeyForm = new ScheduleListForm(_api, _session);
            _scheduleHotkeyForm.FormClosing += (_, e) =>
            {
                e.Cancel = true;
                _scheduleHotkeyForm?.Hide();
            };
            _scheduleHotkeyForm.Show();
            return;
        }

        if (_scheduleHotkeyForm.Visible)
        {
            _scheduleHotkeyForm.Hide();
        }
        else
        {
            _scheduleHotkeyForm.Show();
            _scheduleHotkeyForm.Activate();
        }
    }

    private void ToggleDutyStatusWindow()
    {
        if (!_session.IsLoggedIn)
        {
            MessageBox.Show("먼저 로그인해주세요.", "복무상황", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (_dutyHotkeyForm is null || _dutyHotkeyForm.IsDisposed)
        {
            _dutyHotkeyForm = new DutyRegisterForm(_api);
            _dutyHotkeyForm.FormClosing += (_, e) =>
            {
                e.Cancel = true;
                _dutyHotkeyForm?.Hide();
            };
            _dutyHotkeyForm.Show();
            return;
        }

        if (_dutyHotkeyForm.Visible)
        {
            _dutyHotkeyForm.Hide();
        }
        else
        {
            _dutyHotkeyForm.Show();
            _dutyHotkeyForm.Activate();
        }
    }

    private void RunOnUiThread(Action action)
    {
        if (_uiThreadHandle.InvokeRequired)
        {
            _uiThreadHandle.BeginInvoke(action);
        }
        else
        {
            action();
        }
    }

    private void OnConnectionStateChanged(ConnectionState state)
    {
        RunOnUiThread(() =>
        {
            _connectionStatusItem.Text = state switch
            {
                ConnectionState.Connected => "연결 상태: 연결됨",
                ConnectionState.Connecting => "연결 상태: 연결 중...",
                _ => "연결 상태: 연결 끊김",
            };

            _connectionStatusColor = state switch
            {
                ConnectionState.Connected => UiTheme.Success,
                ConnectionState.Connecting => UiTheme.TextSecondary,
                _ => UiTheme.Danger,
            };

            _trayIcon.Text = state switch
            {
                ConnectionState.Connected => "LMS 연동 프로그램 - 연결됨",
                ConnectionState.Connecting => "LMS 연동 프로그램 - 연결 중",
                _ => "LMS 연동 프로그램 - 연결 끊김",
            };
        });
    }

    private void OnSessionChanged()
    {
        RunOnUiThread(() =>
        {
            _userInfoItem.Enabled = _session.IsLoggedIn;
            _loginItem.Text = _session.IsLoggedIn
                ? $"다시 로그인 ({_session.Profile?.Name})"
                : "로그인...";
        });
    }

    private void OnScheduleReminderRaised(string title, string message)
    {
        _pendingNoticeLink = null;
        RunOnUiThread(() => _trayIcon.ShowBalloonTip(6000, title, message, ToolTipIcon.Info));
    }

    private void OnLicenseStatusChanged(LicenseStatus status)
    {
        RunOnUiThread(() =>
        {
            var (text, color, mark) = status switch
            {
                LicenseStatus.Valid => ("라이센스: 인증됨", UiTheme.Success, (bool?)true),
                LicenseStatus.Invalid => ("라이센스: 인증 실패", UiTheme.Danger, (bool?)false),
                LicenseStatus.NotConfigured => ("라이센스: 미설정", UiTheme.TextSecondary, (bool?)null),
                _ => ("라이센스: 확인 전", UiTheme.TextSecondary, (bool?)null),
            };

            _licenseStatusItem.Text = text;
            _licenseStatusColor = color;
            _licenseStatusItem.Image?.Dispose();
            _licenseStatusItem.Image = UiTheme.CreateStatusIcon(color, mark);
        });
    }

    /// <summary>
    /// 학사 일정이 Windows 쪽에서 등록/수정/삭제되었을 때 호출됩니다. 배경화면 오버레이를
    /// 30분 타이머를 기다리지 않고 바로 갱신합니다. 웹 브라우저 쪽 새로고침은 별도로 알릴 필요가
    /// 없습니다 — 이 변경도 기존 HTTP API를 통해 이루어지므로, 서버가 DB 커밋 시점에 자동으로
    /// domain.event를 발행해 웹 클라이언트에게 전달합니다(웹소켓_데이터통신규칙.md 참고).
    /// </summary>
    private void OnScheduleChanged()
    {
        _scheduleOverlayService.RefreshNow();
        _workJournalService.RefreshNow();
    }

    /// <summary>
    /// 실시간 연동 서버로부터 "이 scope가 바뀌었다"는 알림을 받았을 때 호출됩니다(웹 브라우저 등
    /// 다른 클라이언트가 변경한 경우 포함). payload에는 실제 데이터가 없으므로, type을 보고
    /// 필요한 기존 화면/서비스만 즉시 다시 조회하도록 합니다.
    /// </summary>
    private void OnRealtimeScopeChanged(string scope, string type)
    {
        // request(요청사항) · training(법정연수) · notice(알림)는 업무 일지의 "확인 필요" 요약에만
        // 반영되면 되므로, 학사달력 오버레이/복무 배너는 건드리지 않고 업무 일지만 다시 조회한다
        // (학사달력외_연동가이드.md — 세 기능 모두 진행 중인 것만 다시 읽는 전용 API를 쓴다).
        if (scope is "request" or "training" or "notice")
        {
            RunOnUiThread(() => _workJournalService.RefreshNow());
            return;
        }

        if (scope != "calendar")
        {
            return;
        }

        RunOnUiThread(() =>
        {
            if (type.StartsWith("work.calendar.duty", StringComparison.Ordinal))
            {
                _dutyService.RefreshNow();
            }
            else
            {
                // work.calendar.event(학사 일정), work.calendar.todo(할일), resync(재동기화) 등은
                // 배경화면 학사달력 오버레이를 즉시 갱신한다.
                _scheduleOverlayService.RefreshNow();
            }

            // 할일/알림 대상 일정도 업무 일지에 반영되므로 항상 함께 갱신한다.
            _workJournalService.RefreshNow();
        });
    }

    /// <summary>
    /// domain.event 원본을 그대로 받아, 학사 일정의 담당업무(deptId)가 바뀌어 "내 업무"가
    /// 되었거나 빠졌는지 판단합니다(웹소켓_데이터통신규칙.md §7-A). 배경화면 오버레이·업무 일지
    /// 갱신 자체는 위 OnRealtimeScopeChanged에서 이미 이루어지므로, 여기서는 트레이 알림만 만듭니다.
    /// </summary>
    private void OnDomainEventReceived(DomainEventData ev)
    {
        // 다른 곳(웹이든 다른 PC의 C#이든)에서 로그아웃하면 서버가 내 개인 Room으로
        // 이 이벤트를 발행한다(웹소켓_데이터통신규칙.md §7-B). 서버가 세션을 강제로 끊는
        // 것은 아니므로, 이걸 받은 클라이언트가 스스로 로그아웃 상태로 맞추는 것뿐이다.
        // 별도 구독 없이도 로그인 시 자동으로 들어가 있는 개인 Room을 통해 온다.
        if (ev.Type == "work.session.revoked")
        {
            RunOnUiThread(() =>
            {
                if (!_session.IsLoggedIn)
                {
                    return;
                }

                _session.Clear();
                _pendingNoticeLink = null;
                _trayIcon.ShowBalloonTip(6000, "로그아웃됨",
                    "다른 곳에서 로그아웃되어 연결이 해제되었습니다.", ToolTipIcon.Info);
            });
            return;
        }

        // 공지/요청 등록 시 웹이 재조회 없이 바로 토스트를 띄우라고 함께 보내는 표시용
        // 필드(웹소켓_데이터통신규칙.md §7-C). scope=notice에 대한 기존 뱃지/목록 갱신
        // (OnRealtimeScopeChanged가 이미 처리)은 이것과 무관하게 그대로 계속 동작해야
        // 하므로, 여기서는 새 팝업만 "추가"할 뿐 그 로직을 대체하지 않는다. message가
        // 없으면(구버전 서버이거나 이 이벤트 타입이 처음부터 안 보내는 경우) 조용히 무시한다.
        if (ev.Type == "work.notice.created")
        {
            var title = ev.Message?.Title;
            if (string.IsNullOrWhiteSpace(title))
            {
                return;
            }

            var body = ev.Message?.Body ?? "";
            // 서버가 title 80자·body 200자로 잘라 보내지만, 방어적으로 한 번 더 자른다.
            if (title.Length > 80) title = title[..80];
            if (body.Length > 200) body = body[..200];

            RunOnUiThread(() =>
            {
                _pendingNoticeLink = ev.Message?.Link;
                _trayIcon.ShowBalloonTip(8000, title, body, ToolTipIcon.Info);
            });
            return;
        }

        RunOnUiThread(() => _myDutyChangeService.HandleDomainEvent(ev));
    }

    /// <summary>공지 토스트를 클릭하면 SSO 자동 로그인으로 해당 글을 바로 연다. 다른 풍선
    /// (일정 알림/담당업무 변경 알림)을 클릭했을 때는 <see cref="_pendingNoticeLink"/>가
    /// null이므로 아무 일도 일어나지 않는다.</summary>
    private void OnNoticeBalloonClicked(object? sender, EventArgs e)
    {
        var link = _pendingNoticeLink;
        _pendingNoticeLink = null;
        if (string.IsNullOrWhiteSpace(link))
        {
            return;
        }

        _ = SsoLinkOpener.OpenAsync(_api, _session, link);
    }

    private void OnMyDutyChangeNotify(string message)
    {
        _pendingNoticeLink = null;
        RunOnUiThread(() => _trayIcon.ShowBalloonTip(6000, "담당업무 변경 알림", message, ToolTipIcon.Info));
    }

    /// <summary>트레이 왼쪽 클릭 창(<see cref="TrayControlPanelForm"/>) 헤더의 "로그아웃" 버튼.
    /// 서버에도 로그아웃을 알려(php/auth/ws_logout.php) 다른 화면(웹, 다른 PC)에도
    /// work.session.revoked로 전파되게 하고, 이 프로그램의 로컬 세션도 즉시 정리한다.</summary>
    private async void OnLogoutRequested()
    {
        if (!_session.IsLoggedIn)
        {
            return;
        }

        await _api.LogoutAsync();
        _session.Clear();

        // 명시적으로 로그아웃했는데 다음 실행 때 자동 로그인으로 바로 다시 로그인되면
        // 로그아웃한 의미가 없다(공용 PC에서 자리를 비우기 전 로그아웃하는 경우 등) —
        // 자동 로그인을 켜둔 상태였다면 함께 끄고 저장해 둔 암호화 비밀번호도 지운다.
        if (_settings.AutoLoginEnabled)
        {
            _settings.AutoLoginEnabled = false;
            _settings.AutoLoginProtectedPassword = null;
            SettingsStore.Save(_settings);
        }
    }

    /// <summary>
    /// C#에서 이미 로그인(WSSESSID 보유)된 상태면 SSO 1회용 티켓을 발급받아 그 주소로 바로
    /// 열어서(SSO 자동 로그인 적용 안내.md §5) 브라우저가 다시 로그인하지 않도록 한다.
    /// 티켓 발급이 실패하면(세션 만료 등) 평소처럼 로그인 화면 주소를 연다.
    /// </summary>
    private async void OnWorkSupportPageClicked(object? sender, EventArgs e)
    {
        var url = _settings.WorkSupportPageUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            MessageBox.Show("교무업무 페이지 주소가 설정되어 있지 않습니다. 환경설정 > 네트워크에서 설정해주세요.",
                "교무업무 페이지", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (_session.IsLoggedIn)
        {
            try
            {
                var ticket = await _api.GetSsoTicketAsync();
                if (ticket.Ok && !string.IsNullOrWhiteSpace(ticket.Data?.LoginUrl))
                {
                    System.Diagnostics.Process.Start(
                        new System.Diagnostics.ProcessStartInfo(ticket.Data!.LoginUrl) { UseShellExecute = true });
                    return;
                }
            }
            catch
            {
                // 티켓 발급 실패(세션 만료 등)는 치명적이지 않다 — 아래에서 평소 로그인 화면을 연다.
            }
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"교무업무 페이지를 열 수 없습니다: {ex.Message}",
                "교무업무 페이지", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void OnLoginClicked(object? sender, EventArgs e)
    {
        using var form = new LoginForm(_api, _session, _settings.SavedLoginId, _settings.AutoLoginEnabled, _settings.SchoolName);
        if (form.ShowDialog() != DialogResult.OK)
        {
            return;
        }

        // 자동 로그인을 켜두면 아이디 저장 체크 여부와 무관하게 아이디를 함께 저장한다
        // (아이디 없이는 다음 실행 때 자동 로그인을 할 수 없으므로).
        _settings.SavedLoginId = (form.SaveLoginId || form.AutoLoginEnabled) ? form.LoginId : null;
        _settings.AutoLoginEnabled = form.AutoLoginEnabled;
        _settings.AutoLoginProtectedPassword = form.AutoLoginEnabled
            ? DeviceTokenProtector.Protect(form.EnteredPassword)
            : null;

        RunPostLoginSideEffects();
    }

    /// <summary>수동 로그인(<see cref="OnLoginClicked"/>)과 자동 로그인(<see cref="TryAutoLoginAsync"/>)
    /// 성공 뒤 공통으로 해야 하는 일들 — 학교명 채우기, 설정 저장, 각종 서비스 갱신, 첫 시작
    /// 알림 모달 표시.</summary>
    private void RunPostLoginSideEffects()
    {
        // 최초 로그인 시 학교명이 비어 있으면 서버에 등록된 학교명으로 채워준다.
        var schoolName = _session.Profile?.SchoolName;
        if (string.IsNullOrWhiteSpace(_settings.SchoolName) && !string.IsNullOrWhiteSpace(schoolName))
        {
            _settings.SchoolName = schoolName!;
        }

        SettingsStore.Save(_settings);
        _scheduleOverlayService.ApplySettings();
        // 업무 일지는 로그인 계정(담당업무) 기준으로 필터링하므로, 로그인 전에는 조회를
        // 건너뛰고 비어 있는 채로 남아 있었다. 로그인 직후 반드시 한 번 다시 조회해야 한다.
        _workJournalService.RefreshNow();
        _ = _licenseGuardService.CheckAsync();
        // "하루에 첫 로그인을 했을 때 자동 출력" 요구사항 — 예전에는 08:30~10:00라는
        // 고정 시간대에만 인쇄를 시도해서, 실제 로그인 시각이 그 창을 벗어나면 그날은
        // 인쇄가 안 됐다. 로그인(수동·자동 모두) 직후 곧바로 오늘 첫 인쇄인지 확인한다.
        _autoPrintService.RefreshNow();

        var today = DateTime.Today.ToString("yyyy-MM-dd");
        if (_settings.ShowStartupNoticeModal && _settings.StartupNoticeSuppressedDate != today)
        {
            using var summary = new StartupSummaryForm(_api, _session, OpenTrayControlPanel);
            summary.ShowDialog();

            if (summary.SuppressToday)
            {
                _settings.StartupNoticeSuppressedDate = today;
                SettingsStore.Save(_settings);
            }
        }
    }

    /// <summary>트레이 아이콘 왼쪽 클릭(<see cref="TrayControlPanelForm"/>)과, 오늘의 알림
    /// 팝업의 "메인 창 열기" 버튼이 공유하는 열기 로직. 이미 열려 있으면 새로 만들지 않고
    /// 기존 창을 앞으로 가져온다.</summary>
    private void OpenTrayControlPanel()
    {
        if (_trayControlPanel is { IsDisposed: false })
        {
            if (_trayControlPanel.WindowState == FormWindowState.Minimized)
            {
                _trayControlPanel.WindowState = FormWindowState.Normal;
            }

            _trayControlPanel.Activate();
            return;
        }

        _trayControlPanel = new TrayControlPanelForm((ContextMenuStrip)_trayIcon.ContextMenuStrip!, _session, OnLogoutRequested);
        _trayControlPanel.FormClosed += (_, _) => _trayControlPanel = null;
        _trayControlPanel.Show();
        _trayControlPanel.Activate();
    }

    private void OnUserInfoClicked(object? sender, EventArgs e)
    {
        if (!_session.IsLoggedIn)
        {
            MessageBox.Show("먼저 로그인해주세요.", "사용자 정보", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        using var form = new UserInfoForm(_api, _session);
        form.ShowDialog();
    }

    /// <summary>개인일정은 서버/DB와 무관한 로컬 전용 기능이라 로그인 여부와 상관없이 항상 열 수 있다.
    /// 닫힌 뒤 업무 일지를 다시 그려서, 방금 추가·수정·삭제한 개인일정이 바로 반영되게 한다.</summary>
    private void OnPersonalScheduleClicked(object? sender, EventArgs e)
    {
        using var form = new PersonalScheduleForm(_personalScheduleStore);
        form.ShowDialog();
        _workJournalService.RefreshNow();
    }

    private void OnScheduleRegisterClicked(object? sender, EventArgs e)
    {
        if (!_session.IsLoggedIn)
        {
            MessageBox.Show("먼저 로그인해주세요.", "학사 일정", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        using var form = new ScheduleRegisterForm(_api, _session);
        form.ShowDialog();
    }

    private void OnScheduleListClicked(object? sender, EventArgs e)
    {
        if (!_session.IsLoggedIn)
        {
            MessageBox.Show("먼저 로그인해주세요.", "학사 일정", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        using var form = new ScheduleListForm(_api, _session);
        form.ShowDialog();
    }

    private void OnDutyRegisterClicked(object? sender, EventArgs e)
    {
        if (!_session.IsLoggedIn)
        {
            MessageBox.Show("먼저 로그인해주세요.", "복무등록", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        using var form = new DutyRegisterForm(_api);
        form.ShowDialog();
    }

    private void OnTodoRegisterClicked(object? sender, EventArgs e)
    {
        if (!_session.IsLoggedIn)
        {
            MessageBox.Show("먼저 로그인해주세요.", "할일등록", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        using var form = new TodoRegisterForm(_api, _session);
        form.ShowDialog();
    }

    private bool RequireLoginForBasicInfo()
    {
        if (_session.IsLoggedIn)
        {
            return true;
        }

        MessageBox.Show("먼저 로그인해주세요.", "기본정보", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return false;
    }

    private void OnRequestsClicked(object? sender, EventArgs e)
    {
        if (!RequireLoginForBasicInfo()) return;
        using var form = new RequestsForm(_api);
        form.ShowDialog();
    }

    private void OnSchoolInfoClicked(object? sender, EventArgs e)
    {
        if (!RequireLoginForBasicInfo()) return;
        using var form = new SchoolInfoForm(_api);
        form.ShowDialog();
    }

    private void OnSharedAccountsClicked(object? sender, EventArgs e)
    {
        if (!RequireLoginForBasicInfo()) return;
        using var form = new SharedAccountsForm(_api);
        form.ShowDialog();
    }

    private void OnMeetingsClicked(object? sender, EventArgs e)
    {
        if (!RequireLoginForBasicInfo()) return;
        using var form = new MeetingsForm(_api);
        form.ShowDialog();
    }

    private void OnGuideDocsClicked(object? sender, EventArgs e)
    {
        if (!RequireLoginForBasicInfo()) return;
        using var form = new GuideDocsForm(_api);
        form.ShowDialog();
    }

    private void OnOptionsClicked(object? sender, EventArgs e)
    {
        using var form = new OptionsForm(_settings, _api);
        if (form.ShowDialog() == DialogResult.OK)
        {
            SettingsStore.Save(_settings);
            AutoStartManager.SetEnabled(_settings.AutoStartWithWindows);
            _scheduleOverlayService.ApplySettings();
            _workJournalService.ApplySettings();
            RegisterHotkeys();

            // 라이센스 인증키는 로그인 직후에만 검사했었는데, 이미 로그인한 상태에서
            // 환경설정으로 인증키를 새로 입력/수정하는 경우가 더 흔하므로 저장 시에도 다시 검사한다.
            if (_session.IsLoggedIn)
            {
                _ = _licenseGuardService.CheckAsync();
            }

            MessageBox.Show(
                "설정이 저장되었습니다. 웹소켓 서버/WorkSupport 서버 주소 변경 사항은 " +
                "프로그램을 다시 시작해야 적용됩니다.",
                "환경설정", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private async void OnCheckUpdateClicked(object? sender, EventArgs e)
    {
        var updateService = new UpdateService(_settings);
        UpdateCheckOutcome outcome;
        try
        {
            outcome = await updateService.CheckForUpdateAsync();
        }
        catch (Exception ex)
        {
            RealtimeLog.Write($"[업데이트] 확인 중 예외 발생: {ex.Message}");
            MessageBox.Show(
                "업데이트 확인 중 오류가 발생했습니다.\n자세한 원인은 \"실시간 연동 로그 열기...\"에 남아 있습니다.",
                "업데이트 확인", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (outcome.Result == UpdateCheckResult.Available)
        {
            // 확인 → 안내 팝업 → 동의 시 진행률 표시까지는 UpdateFlow가 전담한다.
            if (UpdateFlow.Run(updateService, outcome))
            {
                _trayIcon.Visible = false;
                ExitThread();
            }
            return;
        }

        // "이미 최신 버전"과 "확인 자체에 실패함"을 구분해서 보여준다 — 예전에는 둘 다 같은
        // 메시지였어서, 업데이트 서버 주소가 잘못되어도 마치 최신 버전인 것처럼 보였다.
        var (text, icon) = outcome.Result switch
        {
            UpdateCheckResult.UpToDate =>
                ("현재 최신 버전을 사용 중입니다.", MessageBoxIcon.Information),
            _ =>
                ("업데이트 서버에서 버전 정보를 가져오지 못했습니다.\n" +
                 "환경설정 > 네트워크의 \"업데이트 서버\" 주소를 확인해주세요.\n" +
                 "자세한 원인은 트레이 메뉴 \"실시간 연동 로그 열기...\"에 남아 있습니다.", MessageBoxIcon.Warning),
        };

        MessageBox.Show(text, "업데이트 확인", MessageBoxButtons.OK, icon);
    }

    private void OnOpenRealtimeLogClicked(object? sender, EventArgs e)
    {
        try
        {
            if (!System.IO.File.Exists(RealtimeLog.FilePath))
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(RealtimeLog.FilePath)!);
                System.IO.File.WriteAllText(RealtimeLog.FilePath, "");
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(RealtimeLog.FilePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"로그 파일을 열 수 없습니다: {ex.Message}\n경로: {RealtimeLog.FilePath}",
                "실시간 연동 로그", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void OnExitClicked(object? sender, EventArgs e)
    {
        _trayIcon.Visible = false;
        _dutyService.Dispose();
        _scheduleOverlayService.Dispose();
        _autoPrintService.Dispose();
        _licenseGuardService.Dispose();
        _breakBoardService.Dispose();
        _scheduleReminderService.Dispose();
        _sessionWatcherService.Dispose();
        _workJournalService.Dispose();
        _hotkeyService.Dispose();
        _scheduleHotkeyForm?.Dispose();
        _dutyHotkeyForm?.Dispose();
        _trayControlPanel?.Dispose();
        _api.Dispose();
        _ = _wsClient.StopAsync();
        ExitThread();
    }
}
