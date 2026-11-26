using System;
using System.Threading;
using System.Windows.Forms;
using LmsAgent.App;
using LmsAgent.Configuration;
using LmsAgent.Services;

namespace LmsAgent;

internal static class Program
{
    // 중복 실행 방지용 뮤텍스 이름 (프로그램 전용 GUID)
    private const string SingleInstanceMutexName = "Global\\LmsAgent-6C1B8E1E-6C3B-4B0F-9C0B-70B6F5B6B0B0";

    [STAThread]
    private static void Main(string[] args)
    {
        // 디버거 없이(배포된 exe로) 실행 중에 예상치 못한 예외가 나면, 예전에는 아무 단서도
        // 없이 조용히 죽거나 운영체제의 기본 오류 창만 떴다 — 사용자가 원인을 알려주고
        // 싶어도 보여줄 내용이 없었다. UI 스레드에서 처리되지 않은 예외를 여기서 잡아
        // realtime.log에 전체 스택 추적을 남기고, 클립보드에도 복사해 두어 트레이 메뉴의
        // "실시간 연동 로그 열기"로 바로 확인하거나 그대로 붙여넣어 보낼 수 있게 한다.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => HandleUnhandledException(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                HandleUnhandledException(ex);
            }
        };

        using var singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out var isNewInstance);
        if (!isNewInstance)
        {
            MessageBox.Show("LMS 연동 프로그램이 이미 실행 중입니다.", "LMS Agent",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        var settings = SettingsStore.Load();

        // 매 실행마다 업데이트 서버를 확인합니다. 새 버전이 있으면 안내 창을 띄워 사용자가
        // 지금 업데이트할지 직접 선택하게 하고, 동의하면 진행률 창을 보여주며 내려받아
        // 적용한 뒤 갱신된 프로그램을 재시작합니다. 이 경우 현재 프로세스는 바로 종료합니다.
        var updateService = new UpdateService(settings);
        try
        {
            var outcome = updateService.CheckForUpdateAsync().GetAwaiter().GetResult();
            if (outcome.Result == UpdateCheckResult.Available && UpdateFlow.Run(updateService, outcome))
            {
                return;
            }
        }
        catch (Exception ex)
        {
            RealtimeLog.Write($"[업데이트] 시작 시 확인 중 예외 발생: {ex.Message}");
        }

        // "업데이트했는데 PC를 재시작하면 이전 버전으로 돌아간다"는 보고의 원인 —
        // Windows 자동 실행(레지스트리 Run 키)에 등록된 경로가 지금 실제로 실행 중인
        // exe 경로와 어긋나 있으면(예: 사용자가 새 배포 zip을 다른 폴더에 풀어 그걸
        // 실행하기 시작한 경우), 평소에는 사용자가 새 폴더의 exe를 직접 실행하므로
        // 새 버전이 보이지만, 재시작 시 자동 실행은 레지스트리에 남아있는 옛 경로를
        // 그대로 띄워 예전 버전이 돌아온 것처럼 보인다. 매 실행마다 "지금 이 경로"로
        // 다시 맞춰 두면 드리프트가 쌓이지 않는다.
        AutoStartManager.RefreshRegisteredPathIfEnabled();

        // 업데이트가 없으면 트레이(최소화 상태)로 상시 실행합니다.
        Application.Run(new TrayApplicationContext(settings));
    }

    private static void HandleUnhandledException(Exception ex)
    {
        RealtimeLog.Write($"[예외] 처리되지 않은 예외가 발생했습니다:{Environment.NewLine}{ex}");

        try
        {
            Clipboard.SetText(ex.ToString());
        }
        catch
        {
            // 클립보드 복사 실패는 무시한다(실시간 연동 로그에는 이미 남았다).
        }

        MessageBox.Show(
            "예상치 못한 오류가 발생했습니다. 프로그램은 계속 실행됩니다.\n\n" +
            "자세한 내용(스택 추적)은 클립보드에 복사되었고, 트레이 메뉴 > " +
            "\"실시간 연동 로그 열기\"에서도 확인할 수 있습니다.\n" +
            "개발자에게 전달할 때는 복사된 내용을 그대로 붙여넣어 주세요.\n\n" +
            ex.Message,
            "LMS Agent 오류", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
