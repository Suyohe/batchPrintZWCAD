# Run with Windows PowerShell 5.1 -STA after building BatchPlotter (net48).
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework
$bin = Join-Path $PSScriptRoot '..\bin'
[void][Reflection.Assembly]::LoadFrom((Join-Path $bin 'PdfSharp.dll'))
$plugin = [Reflection.Assembly]::LoadFrom((Join-Path $bin 'BatchPlotter.dll'))
$constructor = $plugin.GetType('ZwcadBatchPlot.BatchPdfPreview').GetConstructors()[0]
$resolve = [ResolveEventHandler]{
    param($sender, $eventArgs)
    if ($eventArgs.Name -like 'BatchPlotter,*') { return $plugin }
}

# Keep the preview and all test output inside a private test directory.
$oldTmp = $env:TMP
$sandbox = Join-Path ([IO.Path]::GetTempPath()) ('LA-preview-test-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($sandbox)
$env:TMP = $sandbox
[AppDomain]::CurrentDomain.add_AssemblyResolve($resolve)
try {
    $original = Join-Path $sandbox 'sheet1.pdf'
    [IO.File]::WriteAllText($original, 'original')
    $jobs = [ZwcadBatchPlot.PlotJob[]]@(1..18 | ForEach-Object {
        $job = [ZwcadBatchPlot.PlotJob]::new()
        $job.SourceFile = "source$($_ % 2).dwg"
        $job.OutputPath = Join-Path $sandbox "sheet$_.pdf"
        $job.Selected = $_ -ne 6
        $job.PaperWidthMm = 400 + $_
        $job.StyleSheet = "style$_.ctb"
        $job
    })
    $batch = $constructor.Invoke((,$jobs))
    try {
        if ($batch.Jobs.Count -ne 17) { throw 'Selection mismatch' }
        $pages = Split-Path $batch.Jobs[0].OutputPath
        if (!$pages.StartsWith("$sandbox\")) { throw 'Unexpected temp path' }
        # Simulate plotting grouped by DWG. Each page width identifies the source row.
        foreach ($job in ($batch.Jobs | Sort-Object SourceFile)) {
            $pdf = [PdfSharp.Pdf.PdfDocument]::new()
            try {
                $page = $pdf.AddPage()
                $page.Width = [PdfSharp.Drawing.XUnit]::FromPoint($job.PaperWidthMm)
                $page.Height = [PdfSharp.Drawing.XUnit]::FromPoint($(if ($job.PaperWidthMm -in @(402,418)) { 65 } else { 290 }))
                $graphics = [PdfSharp.Drawing.XGraphics]::FromPdfPage($page)
                $graphics.DrawRectangle([PdfSharp.Drawing.XPens]::Black, 10, 10, 380, 260)
                $graphics.DrawLine([PdfSharp.Drawing.XPens]::SteelBlue, 10, 10, 390, 270)
                $graphics.Dispose()
                $pdf.Save($job.OutputPath)
            } finally { $pdf.Dispose() }
        }
        $cts = [Threading.CancellationTokenSource]::new()
        # The two sheets intentionally have the same number. An unlabelled library
        # warning also belongs to the sheet that was being plotted.
        $notices = $plugin.GetType('ZwcadBatchPlot.StampSkipNotices')
        $batch.Jobs[0].DrawingNumber = 'A-01'
        $batch.Jobs[1].DrawingNumber = 'A-01'
        $pending = $plugin.GetType('ZwcadBatchPlot.BatchPlotLogger').GetField('PendingLines', [Reflection.BindingFlags]'NonPublic,Static').GetValue($null)
        $generate = [Action[ZwcadBatchPlot.BatchPreviewWindow]]{
            param($viewer)
            foreach ($job in ($batch.Jobs | Sort-Object SourceFile)) {
                if ($job -eq $batch.Jobs[1]) {
                    $notices.GetMethod('Add').Invoke($null, @($job.PSObject.BaseObject, 'excluded-stamp'))
                    $notices.GetMethod('Add').Invoke($null, @($null, 'excluded-library'))
                }
                if ($job -eq $batch.Jobs[0]) {
                    $notices.GetMethod('Add').Invoke($null, @($job.PSObject.BaseObject, 'kept-qr'))
                    $pending.Add('preview-style-diagnostic')
                }
                $batch.CapturePage($job)
                $viewer.PageCompleted($job, [NullString]::Value)
            }
        }
        $window = [ZwcadBatchPlot.BatchPreviewWindow]::new($batch.Jobs, 'PDF', $cts, $generate)
        $window.ShowInTaskbar = $false
        $window.Opacity = 0
        $window.WindowStartupLocation = 'Manual'
        $window.Left = -20000
        $window.Top = -20000
        $checks = @{ Error = $null }
        $window.add_ContentRendered({
            [void]$window.Dispatcher.BeginInvoke([Action]{
                try {
                    $list = $window.FindName('_list')
                    $sheets = $window.FindName('_sheets')
                    if (!$window.FindName('_print').IsEnabled) { throw ("Print disabled: " + $window.FindName("_status").Text + " " + $sheets.Children[0].Child.Children[1].Text) }
                    if ($null -eq $list.Items[0].Thumbnail) { throw $sheets.Children[0].Child.Children[1].Text }
                    if ($sheets.Children[0].Child.Children[0].Source.PixelWidth -le 256) {
                        throw ('Missing full resolution: ' + $sheets.Children[0].Child.Children[1].Text)
                    }
                    for ($i = 0; $i -lt 17; $i++) {
                        $row = if ($i -lt 5) { $i + 1 } else { $i + 2 }
                        if ($list.Items[$i].FileName -ne "sheet$row.pdf" -or
                            $batch.Jobs[$i].StyleSheet -ne "style$row.ctb") { throw "Wrong page or style at $i" }
                    }
                    $window.FindName('_next').RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Button]::ClickEvent))
                    $window.UpdateLayout()
                    if ($list.SelectedIndex -ne 1) { throw "Next page failed" }
                    $list.SelectedIndex = 16
                    $window.UpdateLayout()
                    if ($list.SelectedIndex -ne 16) { throw 'Last extra-wide page failed' }
                    $list.SelectedIndex = 11
                    $window.UpdateLayout()
                    foreach ($action in 'ZoomOut_Click','ZoomOut_Click','ZoomIn_Click','Fit_Click','ZoomOut_Click') {
                        $window.GetType().GetMethod($action, [Reflection.BindingFlags]'NonPublic,Instance').Invoke($window,@($null,$null))
                        $window.UpdateLayout()
                        if ($list.SelectedIndex -ne 11 -or $window.FindName('_counter').Text -ne '12 / 17') {
                            throw "Zoom lost the current page after $action"
                        }
                        $viewer = $window.FindName('_viewer')
                        $sheet = $sheets.Children[11]
                        $y = $sheet.TranslatePoint([Windows.Point]::new(0,0),$viewer).Y
                        $center = $viewer.ViewportHeight / 2
                        if ($y -gt $center -or $y + $sheet.ActualHeight -lt $center) { throw 'Page 12 moved off center' }
                    }
                    $window.FindName('_next').RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Button]::ClickEvent))
                    $window.UpdateLayout()
                    if ($list.SelectedIndex -ne 12) { throw 'Next after zoom did not go to page 13' }
                    $list.SelectedIndex = 1
                    $window.UpdateLayout()
                    $zoom = $window.GetType().GetMethod('ZoomIn_Click', [Reflection.BindingFlags]'NonPublic,Instance')
                    for ($i = 0; $i -lt 9; $i++) {
                        $zoom.Invoke($window, @($null, $null))
                        $window.UpdateLayout()
                        $sheet = $sheets.Children[1]
                        $y = $sheet.TranslatePoint([Windows.Point]::new(0,0),$viewer).Y
                        if ($list.SelectedIndex -ne 1 -or $y -ge $viewer.ViewportHeight -or $y + $sheet.ActualHeight -le 0) {
                            throw 'Zoom pushed extra-wide page out of view'
                        }
                    }
                    $window.GetType().GetMethod('Fit_Click', [Reflection.BindingFlags]'NonPublic,Instance').Invoke($window,@($null,$null))
                    $list.SelectedIndex = 0
                    $window.UpdateLayout()
                    $previousWidth = $sheets.Children[0].Width
                    $zoom = $window.GetType().GetMethod('ZoomIn_Click', [Reflection.BindingFlags]'NonPublic,Instance')
                    $zoom.Invoke($window, @($null, $null))
                    if ($sheets.Children[0].Width -le $previousWidth) { throw 'Zoom failed' }
                    if ($batch.SelectedStampSummary() -notmatch 'excluded-stamp') { throw 'Missing preview warning' }
                    $list.Items[1].Included = $false
                    $summary = $batch.SelectedStampSummary()
                    if ($summary -match 'excluded-' -or $summary -notmatch 'kept-qr') { throw "Wrong stamp warnings: $summary" }
                    $list.Items[1].Included = $true
                    if ($batch.SelectedStampSummary() -notmatch 'excluded-library') { throw 'Lost unlabelled warning' }
                    $list.Items[1].Included = $false
                    if ($batch.SelectedPages().Count -ne 16 -or !$jobs[1].Selected) { throw 'Selection isolation failed' }
                    $window.FindName('_print').RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Button]::ClickEvent))
                } catch {
                    $checks.Error = $_
                    $window.Close()
                }
            })
        })
        $accepted = $window.ShowDialog()
        if ($checks.Error) { throw $checks.Error }
        if (!$accepted) { throw 'Print selection was not accepted' }
        $log = [Collections.Generic.List[string]]::new()
        $batch.AppendDiagnosticsTo($log)
        $batch.AppendDiagnosticsTo($log)
        if (@($log | Where-Object { $_ -eq 'preview-style-diagnostic' }).Count -ne 1 -or $pending.Count) {
            throw 'Preview diagnostic lost, duplicated or leaked'
        }
        $selected = $batch.SelectedPages()
        $publish = $plugin.GetType('ZwcadBatchPlot.PdfRasterExport').GetMethod('PublishPreviewPage', [Reflection.BindingFlags]'NonPublic,Static')
        $settings = [ZwcadBatchPlot.AppSettings]::new()
        $targets = [Collections.Generic.Dictionary[ZwcadBatchPlot.PlotJob,string]]::new()
        foreach ($job in $jobs) { $targets.Add($job, (Join-Path $sandbox ("output-" + $job.OutputFileName))) }
        foreach ($stopAt in @(1,3)) {
            $stopToken = [Threading.CancellationTokenSource]::new()
            $counts = @{ Started = 0; Saved = 0 }
            $before = [Action[ZwcadBatchPlot.PlotJob]]{
                param($job)
                $counts.Started++
                if ($counts.Started -eq $stopAt) { $stopToken.Cancel() }
            }
            $saved = [Action[ZwcadBatchPlot.PlotJob]]{ param($job) $counts.Saved++ }
            try {
                $batch.PublishSelected($targets, $settings, $stopToken.Token, $before, $saved)
                throw 'Publishing ignored cancellation'
            } catch [OperationCanceledException] {
                $files = @(Get-ChildItem -LiteralPath $sandbox -Filter 'output-*.pdf')
                if ($counts.Saved -ne ($stopAt - 1) -or $files.Count -ne $counts.Saved -or (Test-Path $targets[$jobs[1]])) {
                    throw "Wrong output count on cancellation at $stopAt"
                }
            } finally { $stopToken.Dispose() }
        }
        $output = Join-Path $sandbox 'copy.pdf'
        $publish.Invoke($null, @($selected[$jobs[0]].PSObject.BaseObject, $output.PSObject.BaseObject, $settings.PSObject.BaseObject))
        if ((Get-FileHash $output).Hash -ne (Get-FileHash $selected[$jobs[0]]).Hash) { throw 'Output bytes changed' }
        $mergeFiles = [string[]]@($jobs | Where-Object { $selected.ContainsKey($_) } | ForEach-Object { $selected[$_] })
        $merged = Join-Path $sandbox 'merged.pdf'
        [ZwcadBatchPlot.PdfDocumentService]::Merge($mergeFiles, $merged)
        $pdf = [PdfSharp.Pdf.IO.PdfReader]::Open($merged, [PdfSharp.Pdf.IO.PdfDocumentOpenMode]::Import)
        try {
            if ($pdf.PageCount -ne 16 -or $pdf.Outlines.Count -ne 16) { throw 'Page count or bookmarks changed' }
            $row = 1
            for ($i = 0; $i -lt 16; $i++) {
                if ($row -in @(2,6)) { $row++ }
                if ($pdf.Pages[$i].Width.Point -ne (400 + $row)) { throw "Wrong page at $i" }
                $row++
            }
        } finally { $pdf.Dispose() }
        # Compare PDFium pixels for every retained page, including extra-wide paper.
        function Get-PagePixels($reader, $index) {
            $page = $reader.GetPageReader($index)
            try { [Convert]::ToBase64String($page.GetImage()) } finally { $page.Dispose() }
        }
        $dimensions = [Docnet.Core.Models.PageDimensions]::new(500,500)
        $lib = [Docnet.Core.DocLib]::Instance
        $all = $lib.GetDocReader([IO.File]::ReadAllBytes($merged), $dimensions)
        try {
            for ($i = 0; $i -lt $mergeFiles.Length; $i++) {
                $one = $lib.GetDocReader([IO.File]::ReadAllBytes($mergeFiles[$i]), $dimensions)
                try {
                    if ((Get-PagePixels $one 0) -cne (Get-PagePixels $all $i)) { throw "Rendering changed on page $i" }
                } finally { $one.Dispose() }
            }
        } finally { $all.Dispose() }
        $batch.Jobs[0].PaperWidthMm = 99
    } finally { $batch.Dispose(); $cts.Dispose() }
    if ((Test-Path $pages) -or $jobs[0].OutputPath -ne $original -or
        $jobs[0].PaperWidthMm -ne 401 -or [IO.File]::ReadAllText($original) -ne 'original') {
        throw 'Temporary pages or changes to original jobs/files remain'
    }

    $cts = [Threading.CancellationTokenSource]::new()
    $partial = $constructor.Invoke((,$jobs))
    try {
        $first = $partial.Jobs[0].OutputPath
        [IO.File]::WriteAllText($first, 'partial')
        $stop = [Action[ZwcadBatchPlot.BatchPreviewWindow]]{
            param($viewer)
            $viewer.PageCompleted($partial.Jobs[0], 'Simulated CAD failure')
            [IO.File]::Copy($output, $partial.Jobs[1].OutputPath)
            $viewer.PageCompleted($partial.Jobs[1], [NullString]::Value)
            $viewer.Close()
        }
        $window = [ZwcadBatchPlot.BatchPreviewWindow]::new($partial.Jobs, 'PDF', $cts, $stop)
        $window.ShowInTaskbar = $false
        $window.Opacity = 0
        [void]$window.ShowDialog()
        if (!$cts.IsCancellationRequested) { throw 'Stop did not request cancellation' }
        if ($partial.Jobs[0].Selected -or !$window.FindName('_list').Items[1].Thumbnail) { throw 'Failure isolation failed' }
    } finally {
        $partial.Dispose()
        $cts.Dispose()
    }
    if ((Test-Path $first) -or !(Test-Path $output)) { throw 'Incorrect cancellation cleanup' }
    Write-Output 'PASS: WPF + PDFium, 17 pages, 16 selected, zoom navigation, CTB, filtered stamp notices, diagnostics, identical PDF copy, merged page pixels, failure isolation, stop counts and cleanup'
} finally {
    [AppDomain]::CurrentDomain.remove_AssemblyResolve($resolve)
    $env:TMP = $oldTmp
    $resolved = (Resolve-Path -LiteralPath $sandbox).Path
    if ($resolved -eq $sandbox -and (Split-Path $resolved -Leaf) -match '^LA-preview-test-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
