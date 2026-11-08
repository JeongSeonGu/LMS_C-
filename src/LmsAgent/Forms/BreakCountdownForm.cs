using System;
using System.Drawing;
using System.Windows.Forms;
using LmsAgent.Interop;
using LmsAgent.Services;
using Timer = System.Windows.Forms.Timer;

namespace LmsAgent.Forms;

/// <summary>쉬는 시간 종료 2분 전부터 화면 가운데에 남은 시간을 카운트다운으로 보여주는 안내 창입니다.</summary>
public sealed class BreakCountdownForm : Form
{
    private readonly Label _label = new()
    {
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleCenter,
        ForeColor = Color.White,
        Font = new Font("맑은 고딕", 16F, FontStyle.Bold),
    };

    private readonly Timer _timer = new() { Interval = 1000 };
    private DateTime _breakEndAt;

    public BreakCountdownForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        Size = new Size(360, 130);
        BackColor = UiTheme.OrangeDark;
        Controls.Add(_label);

        _timer.Tick += (_, _) => UpdateLabel();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    public void ShowCountdown(Screen screen, DateTime breakEndAt)
    {
        _breakEndAt = breakEndAt;

        var area = screen.WorkingArea;
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);

        UpdateLabel();

        if (!Visible)
        {
            Show();
        }

        // 쉬는 시간 동안 이미 전체화면으로 떠 있는 전자칠판 브라우저(다른 프로세스)보다
        // 이 카운트다운이 화면 앞으로 나오도록 다시 맨 위로 올린다. TopMost를
        // false→true로 토글하는 방식은(이 저장소에서 과거에 겪은 문제) 활성 창에
        // WM_NCACTIVATE를 보내 다른 창을 깜빡이게 하거나 비활성으로 만들 수 있어,
        // 활성 상태를 건드리지 않는 SetWindowPos(SWP_NOACTIVATE)만 쓴다.
        NativeMethods.SetWindowPos(
            Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);

        _timer.Start();
    }

    public void HideCountdown()
    {
        _timer.Stop();
        Hide();
    }

    private void UpdateLabel()
    {
        var remaining = _breakEndAt - DateTime.Now;
        if (remaining <= TimeSpan.Zero)
        {
            HideCountdown();
            return;
        }

        _label.Text = $"쉬는 시간이 곧 끝납니다\n{(int)remaining.TotalMinutes:00}:{remaining.Seconds:00}";
    }
}
