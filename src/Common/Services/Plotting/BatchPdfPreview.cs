using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace ZwcadBatchPlot;

/// <summary>在预览和正式输出间持有 CAD 单页。勾选只影响本次输出，不能改变主清单的编号或文件名。</summary>
internal sealed class BatchPdfPreview : IDisposable
{
    private readonly string _directory;
    private readonly Dictionary<PlotJob, PlotJob> _originals = new();
    private readonly Dictionary<PlotJob, string[]> _notices = new();
    private readonly List<string> _diagnostics = new();

    public IReadOnlyList<PlotJob> Jobs { get; }

    public BatchPdfPreview(IEnumerable<PlotJob> jobs)
    {
        _directory = Path.Combine(Path.GetTempPath(), "ZwcadBatchPlot", "BatchPreview", Guid.NewGuid().ToString("N"));
        var copies = new List<PlotJob>();
        foreach (var original in jobs.Where(job => job.Selected))
        {
            var copy = original.CopyForPreview(Path.Combine(_directory, $"{copies.Count + 1:D5}.pdf"));
            copies.Add(copy);
            _originals.Add(copy, original);
        }

        Jobs = copies;
        Directory.CreateDirectory(_directory);
    }

    public IReadOnlyDictionary<PlotJob, string> SelectedPages()
        => Jobs.Where(job => job.Selected).ToDictionary(job => _originals[job], job => job.OutputPath);

    public void PublishSelected(IReadOnlyDictionary<PlotJob, string> targets, AppSettings settings,
        CancellationToken cancellation, Action<PlotJob> beforeJob, Action<PlotJob> saved)
    {
        foreach (var page in Jobs)
        {
            var job = _originals[page];
            if (!page.Selected || !targets.TryGetValue(job, out var target)) continue;
            cancellation.ThrowIfCancellationRequested();
            beforeJob(job);
            // 进度窗口处理消息时可能收到“停止”，此时这张尚未写入。
            cancellation.ThrowIfCancellationRequested();
            PdfRasterExport.PublishPreviewPage(page.OutputPath, target, settings);
            saved(job);
        }
    }

    // 以预览任务为键。跨 DWG 的完成顺序可能与清单顺序不同，图号也可能重复。
    public void CapturePage(PlotJob job)
    {
        var notices = StampSkipNotices.TakePageNotices();
        if (notices.Length > 0) _notices[job] = notices;
        CaptureDiagnostics();
    }

    public string SelectedStampSummary() => StampSkipNotices.FormatSummary(
        Jobs.Where(job => job.Selected && _notices.ContainsKey(job)).SelectMany(job => _notices[job]));

    public void CaptureDiagnostics()
    {
        var lines = BatchPlotLogger.DrainPending();
        if (lines.Count == 0) return;
        if (_diagnostics.Count == 0) _diagnostics.Add("[整批预览] CAD 出图诊断");
        _diagnostics.AddRange(lines);
    }

    public void AppendDiagnosticsTo(List<string> printLog)
    {
        printLog.AddRange(_diagnostics);
        _diagnostics.Clear();
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        // 未进入正式打印（返回、停止或失败）时单独保存，避免混入下次打印。
        if (_diagnostics.Count > 0)
        {
            try { BatchPlotLogger.SaveRunLog(_diagnostics); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
