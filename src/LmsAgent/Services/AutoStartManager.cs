using System;
using System.IO;
using Microsoft.Win32;

namespace LmsAgent.Services;

/// <summary>
/// HKCU\...\Run 레지스트리 키를 이용해 Windows 로그인 시 자동 실행 여부를 설정합니다.
/// 관리자 권한이 필요 없는 사용자 단위 설정입니다.
/// </summary>
public static class AutoStartManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "LmsAgent";

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return key?.GetValue(ValueName) is not null;
    }

    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);

        if (enabled)
        {
            var exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "LmsAgent.exe");
            key.SetValue(ValueName, $"\"{exePath}\" --minimized");
        }
        else if (key.GetValue(ValueName) is not null)
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }

    /// <summary>"시작 시 자동 실행"이 켜져 있다면, 레지스트리에 저장된 경로를 지금 실행 중인
    /// exe의 실제 경로로 다시 맞춥니다. 레지스트리 값은 체크박스를 켤 때 그 순간의 경로로
    /// 한 번만 저장되는데, 자동 업데이트는 "같은 폴더 안 파일 내용"만 새 버전으로 바꿀
    /// 뿐이라 보통은 문제가 없지만, 사용자가 새 배포 zip을 다른(또는 새) 폴더에 풀어
    /// 그 사본을 실행하기 시작하면 레지스트리에는 예전 폴더 경로가 그대로 남는다. 그러면
    /// 평소에는(사용자가 직접 새 폴더의 exe를 실행하므로) 업데이트된 버전이 보이지만,
    /// PC를 재시작하면 Windows 자동 실행은 레지스트리의 옛 경로를 그대로 띄워서 예전
    /// 버전이 돌아온 것처럼 보인다("업데이트했는데 PC를 끄고 켜면 이전 버전으로 돌아감").
    /// 매 실행 시작 시 이 메서드를 호출해 두면, 레지스트리 경로가 항상 "지금 실행 중인
    /// 바로 이 exe"를 가리키도록 유지되어 이런 경로 드리프트가 쌓이지 않습니다.</summary>
    public static void RefreshRegisteredPathIfEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        if (key?.GetValue(ValueName) is null)
        {
            return;
        }

        SetEnabled(true);
    }
}
