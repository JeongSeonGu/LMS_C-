using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Printing;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using LmsAgent.Configuration;
using LmsAgent.Networking;

namespace LmsAgent.Services;

/// <summary>
/// 선택한 프린터로 로그인한 사용자의 오늘자 "일일 업무 일지"를 인쇄합니다. 교사들이 흔히
/// 쓰는 수기 업무 일지 양식(수업지도/메모, 업무/학생 체크사항, 상담 및 생활지도 칸으로
/// 구성된 표)을 그대로 종이에 그리고, 그 중 시스템이 아는 내용(날짜·요일·차시·오늘의
/// 담당업무 일정·할일)만 자동으로 채워 넣습니다. 수업 과목처럼 시스템이 모르는 내용은
/// 빈 칸으로 인쇄되어 손으로 적을 수 있습니다.
/// </summary>
public static class PrintingService
{
    private static readonly CultureInfo Korean = new("ko-KR");

    /// <returns>인쇄를 시도했으면(오늘 일정이 없어 건너뛴 경우 포함) true, 프린터 문제 등으로 인쇄할 수 없었으면 false.</returns>
    public static async Task<bool> PrintTodayScheduleAsync(
        WorkSupportApiClient api, SessionManager session, AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.PrinterName))
        {
            return false;
        }

        var today = DateTime.Today;

        var workItems = new List<string>();

        var eventsResult = await api.GetEventsAsync(today.Year, today.Month).ConfigureAwait(true);
        if (eventsResult.Ok && eventsResult.Data is not null)
        {
            var myEvents = eventsResult.Data
                .Where(ev => ev.DeptId is int deptId && session.MyDeptIds.Contains(deptId))
                .Where(ev => ev.StartDateTime.Date <= today && ev.EndDateTime.Date >= today)
                .OrderBy(ev => ev.StartDateTime)
                .ToList();

            foreach (var ev in myEvents)
            {
                var timeText = ev.AllDay ? "종일" : $"{ev.StartDateTime:HH:mm}~{ev.EndDateTime:HH:mm}";
                var location = string.IsNullOrWhiteSpace(ev.Location) ? "" : $" ({ev.Location})";
                workItems.Add($"[{timeText}] {ev.Title}{location}");
            }
        }

        var todoResult = await api.GetTodosAsync().ConfigureAwait(true);
        if (todoResult.Ok && todoResult.Data is not null)
        {
            var myTodayTodos = todoResult.Data
                .Where(t => !t.Done && t.DeptId is int deptId && session.MyDeptIds.Contains(deptId))
                .Where(t => DateTime.TryParse(t.DueDate, out var due) && due.Date == today)
                .ToList();

            workItems.AddRange(myTodayTodos.Select(t => t.Title));
        }

        using var doc = new PrintDocument();
        doc.PrinterSettings.PrinterName = settings.PrinterName;
        if (!doc.PrinterSettings.IsValid)
        {
            return false;
        }

        var periods = settings.Periods
            .Where(p => !p.IsLunch)
            .OrderBy(p => p.Index)
            .ToList();

        doc.PrintPage += (_, e) =>
        {
            var g = e.Graphics;
            if (g is null) return;

            DrawDailyJournal(g, e.MarginBounds, today, periods, workItems);
        };

        doc.Print();
        return true;
    }

    /// <summary>
    /// 교사들이 흔히 쓰는 수기 업무 일지 양식 그대로: 상단에 날짜·요일, 왼쪽에 수업지도
    /// (아침활동+각 교시) 칸과 오른쪽에 메모 칸, 그 아래 업무·학생 체크사항 체크리스트,
    /// 맨 아래 상담 및 생활지도 칸. 수업 과목처럼 시스템이 모르는 내용은 빈 칸으로 두어
    /// 손으로 적을 수 있게 합니다.
    /// </summary>
    private static void DrawDailyJournal(
        Graphics g, Rectangle bounds, DateTime date, IReadOnlyList<PeriodSetting> periods, IReadOnlyList<string> workItems)
    {
        using var borderPen = new Pen(Color.Black, 1.4f);
        using var headerFont = new Font("맑은 고딕", 13F, FontStyle.Bold);
        using var labelFont = new Font("맑은 고딕", 10.5F, FontStyle.Bold);
        using var bodyFont = new Font("맑은 고딕", 10F);

        var x = bounds.Left;
        var width = bounds.Width;
        var y = bounds.Top;

        // ── 상단: 월 일 요일 ─────────────────────────────────────────────
        const int dateHeaderHeight = 40;
        g.DrawRectangle(borderPen, x, y, width, dateHeaderHeight);
        var weekday = date.ToString("ddd", Korean);
        var dateText = $"{date.Month}월   {date.Day}일   {weekday}요일";
        DrawRightAligned(g, dateText, headerFont, new Rectangle(x, y, width - 16, dateHeaderHeight));
        y += dateHeaderHeight;

        // ── 수업지도 / 메모 ──────────────────────────────────────────────
        var classColWidth = (int)(width * 0.72);
        var memoColWidth = width - classColWidth;

        const int sectionHeaderHeight = 28;
        g.DrawRectangle(borderPen, x, y, classColWidth, sectionHeaderHeight);
        g.DrawRectangle(borderPen, x + classColWidth, y, memoColWidth, sectionHeaderHeight);
        DrawCentered(g, "수업지도", labelFont, new Rectangle(x, y, classColWidth, sectionHeaderHeight));
        DrawCentered(g, "메모", labelFont, new Rectangle(x + classColWidth, y, memoColWidth, sectionHeaderHeight));
        y += sectionHeaderHeight;

        var rowLabels = new List<string> { "아침활동" };
        rowLabels.AddRange(periods.Count > 0
            ? periods.Select(p => p.Label)
            : new[] { "1교시", "2교시", "3교시", "4교시", "5교시", "6교시" });

        const int classRowHeight = 34;
        var classGridTop = y;
        var labelColWidth = Math.Min(90, classColWidth / 4);

        foreach (var label in rowLabels)
        {
            g.DrawRectangle(borderPen, x, y, labelColWidth, classRowHeight);
            g.DrawRectangle(borderPen, x + labelColWidth, y, classColWidth - labelColWidth, classRowHeight);
            DrawCentered(g, label, bodyFont, new Rectangle(x, y, labelColWidth, classRowHeight));
            y += classRowHeight;
        }

        g.DrawRectangle(borderPen, x + classColWidth, classGridTop, memoColWidth, classRowHeight * rowLabels.Count);

        // ── 업무 / 학생 체크사항 ─────────────────────────────────────────
        var halfWidth = width / 2;
        g.DrawRectangle(borderPen, x, y, halfWidth, sectionHeaderHeight);
        g.DrawRectangle(borderPen, x + halfWidth, y, width - halfWidth, sectionHeaderHeight);
        DrawCentered(g, "업무", labelFont, new Rectangle(x, y, halfWidth, sectionHeaderHeight));
        DrawCentered(g, "학생 체크사항", labelFont, new Rectangle(x + halfWidth, y, width - halfWidth, sectionHeaderHeight));
        y += sectionHeaderHeight;

        // 업무 칸에는 오늘의 담당업무 일정·할일을 자동으로 채우고, 그보다 적으면 손으로 적을
        // 수 있도록 최소 5줄은 항상 비워 둔다(수기 양식과 동일한 느낌 유지).
        const int checklistRowHeight = 30;
        var checklistRows = Math.Max(5, workItems.Count);

        for (var i = 0; i < checklistRows; i++)
        {
            g.DrawRectangle(borderPen, x, y, halfWidth, checklistRowHeight);
            g.DrawRectangle(borderPen, x + halfWidth, y, width - halfWidth, checklistRowHeight);

            var itemText = i < workItems.Count ? workItems[i] : "";
            DrawChecklistRow(g, bodyFont, new Rectangle(x, y, halfWidth, checklistRowHeight), itemText);
            DrawChecklistRow(g, bodyFont, new Rectangle(x + halfWidth, y, width - halfWidth, checklistRowHeight), "");

            y += checklistRowHeight;
        }

        // ── 상담 및 생활지도 ─────────────────────────────────────────────
        var consultTop = y;
        var consultHeight = Math.Max(90, bounds.Bottom - consultTop);
        g.DrawRectangle(borderPen, x, consultTop, width, consultHeight);
        g.DrawString("상담 및 생활지도", labelFont, Brushes.Black, x + 8, consultTop + 6);
    }

    private static void DrawCentered(Graphics g, string text, Font font, Rectangle cell)
    {
        using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(text, font, Brushes.Black, cell, format);
    }

    private static void DrawRightAligned(Graphics g, string text, Font font, Rectangle cell)
    {
        using var format = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
        g.DrawString(text, font, Brushes.Black, cell, format);
    }

    /// <summary>체크박스(□) + 내용을 한 줄로 그린다. 실제 업무·할일로 채워진 줄은 체크해
    /// 두지 않고 빈 상자로 둔다 — 완료 여부는 교사가 하루를 마치며 직접 표시하는 용도다.</summary>
    private static void DrawChecklistRow(Graphics g, Font font, Rectangle cell, string text)
    {
        using var format = new StringFormat { LineAlignment = StringAlignment.Center };
        var boxSize = 11;
        var boxRect = new Rectangle(cell.Left + 6, cell.Top + (cell.Height - boxSize) / 2, boxSize, boxSize);
        g.DrawRectangle(Pens.Black, boxRect);

        if (!string.IsNullOrEmpty(text))
        {
            var textRect = new Rectangle(cell.Left + boxSize + 14, cell.Top, cell.Width - boxSize - 18, cell.Height);
            g.DrawString(text, font, Brushes.Black, textRect, format);
        }
    }
}
