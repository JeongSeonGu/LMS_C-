using System.Drawing.Printing;
using System.Windows.Forms;
using LmsAgent.Configuration;
using LmsAgent.Services;

namespace LmsAgent.Forms.OptionsPages;

/// <summary>
/// 대분류 "출력" — 사용할 프린터와, 나의 일간 일정 자동 인쇄 여부를 설정합니다.
/// 체크하면 평일 08:30~10:00 사이 프로그램 최초 실행 시 선택한 프린터로
/// 그날 나의 학사 업무 일정을 자동 인쇄합니다.
/// </summary>
public sealed class PrintOptionsPage : UserControl, IOptionsPage
{
    private readonly ComboBox _printerBox = new()
    {
        Left = 130, Top = 20, Width = 260, DropDownStyle = ComboBoxStyle.DropDownList,
    };

    private readonly CheckBox _autoPrintBox = new()
    {
        Left = 130, Top = 55, Width = 300, Text = "나의 일간 일정 자동 출력",
    };

    public string CategoryName => "출력";

    public PrintOptionsPage()
    {
        Dock = DockStyle.Fill;
        BackColor = UiTheme.Surface;
        Font = UiTheme.BaseFont;

        var header = new Label { Left = 16, Top = 0, Width = 400, Height = 24, Text = "출력" };
        UiTheme.StyleHeaderLabel(header);
        Controls.Add(header);

        Controls.Add(new Label { Left = 20, Top = 23, Width = 100, Text = "프린터" });
        Controls.Add(_printerBox);
        Controls.Add(_autoPrintBox);

        var hint = new Label
        {
            Left = 20, Top = 85, Width = 380, Height = 56,
            Text = "체크 시 평일 하루 중 첫 로그인(수동·자동 모두) 직후 선택한 프린터로\n" +
                   "그날의 \"수업지도/메모/업무/학생 체크사항/상담 및 생활지도\" 칸으로 구성된\n" +
                   "일일 업무 일지 양식을 출력하고, 그 중 오늘의 담당업무 일정·할일은 자동으로\n" +
                   "채워 넣습니다.",
        };
        UiTheme.StyleHintLabel(hint);
        Controls.Add(hint);

        foreach (var printer in PrinterSettings.InstalledPrinters)
        {
            _printerBox.Items.Add(printer.ToString());
        }
    }

    public void LoadFrom(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.PrinterName) && _printerBox.Items.Contains(settings.PrinterName))
        {
            _printerBox.SelectedItem = settings.PrinterName;
        }
        else if (_printerBox.Items.Count > 0)
        {
            _printerBox.SelectedIndex = 0;
        }

        _autoPrintBox.Checked = settings.PrintDailyScheduleEnabled;
    }

    public void SaveTo(AppSettings settings)
    {
        settings.PrinterName = _printerBox.SelectedItem as string;
        settings.PrintDailyScheduleEnabled = _autoPrintBox.Checked;
    }

    public string? ValidateSettings()
    {
        if (_autoPrintBox.Checked && _printerBox.SelectedItem is null)
        {
            return "자동 출력을 사용하려면 프린터를 선택하세요.";
        }

        return null;
    }
}
