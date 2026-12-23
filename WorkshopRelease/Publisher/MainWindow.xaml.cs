using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace WorkshopPublisher;

public partial class MainWindow : Window
{
    private readonly Publisher publisher;
    private readonly bool offline;
    private readonly StringBuilder activity = new();
    private readonly Dictionary<string, Request> failed = new(StringComparer.OrdinalIgnoreCase);
    private ProjectRow[] rows = [];
    private bool catalogReady;
    private bool writing;
    private Func<bool, Task>? proceedAction;

    internal MainWindow(Publisher publisher, bool offline)
    {
        this.publisher = publisher;
        this.offline = offline;
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        StageButton.IsEnabled = !offline;
        VerifyButton.IsEnabled = !offline;
        Account.Text = offline ? "VTOL VR   /   Offline" : "VTOL VR   /   Connecting to Steam…";
        activity.AppendLine(publisher.Root);
        UpdateSelection();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        await RunAsync("Scanning releases…", RefreshAsync);
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!writing) return;
        e.Cancel = true;
        StatusLine.Text = "Wait for the operation to finish before closing.";
    }

    private async Task RunAsync(string status, Func<Task> operation, bool writes = false)
    {
        Workspace.IsEnabled = false;
        writing = writes;
        Progress.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = true;
        Log(status);
        try
        {
            await operation();
        }
        catch (Exception ex)
        {
            Log($"Error: {ex.Message}");
            OpenSheet("Could not complete the operation", catalogReady
                ? "Review the details below, then try again."
                : "Refresh the project list before continuing.", ex.Message);
        }
        finally
        {
            writing = false;
            Progress.IsIndeterminate = false;
            Progress.Visibility = Visibility.Collapsed;
            Workspace.IsEnabled = Overlay.Visibility != Visibility.Visible;
        }
    }

    private void Log(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => Log(message));
            return;
        }
        activity.AppendLine(message);
        StatusLine.Text = message;
    }

    private async void RefreshClick(object sender, RoutedEventArgs e) => await RunAsync("Refreshing projects…", RefreshAsync);

    private void SetCatalogReady(bool ready)
    {
        catalogReady = ready;
        CatalogArea.IsEnabled = ready;
        UpdateSelection();
    }

    private async Task RefreshAsync()
    {
        SetCatalogReady(false);
        var catalog = await Task.Run(() => publisher.ScanAsync(offline, initialize: !offline));
        var account = offline ? "VTOL VR   /   Offline · local releases only" : $"VTOL VR   /   Steam: {catalog.Account}";
        var focus = (Projects.SelectedItem as ProjectRow)?.Package.Name;
        var previous = rows;
        rows = catalog.Packages.Select(package => new ProjectRow(package, offline, UpdateSelection,
            Account.Text == account ? previous.FirstOrDefault(old => old.Package.Name == package.Name) : null)).ToArray();
        Account.Text = account;
        Projects.ItemsSource = rows;
        Projects.SelectedItem = rows.FirstOrDefault(row => row.Package.Name == focus)
            ?? rows.FirstOrDefault(row => row.Package.State == State.Changed) ?? rows.FirstOrDefault();
        Empty.Text = "No projects found.";
        Empty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var changed = rows.Count(row => row.CanUpdate && row.Package.State == State.Changed);
        Counts.Text = $"{rows.Length} total   ·   {changed} changed   ·   {rows.Count(row => row.Package.State == State.Blocked)} blocked";
        SelectChanged.IsEnabled = changed > 0;
        SetCatalogReady(true);
        foreach (var item in catalog.Unmatched)
            activity.AppendLine($"No matching project: {item.Title}  #{item.Id}");
        Log(catalog.Unmatched.Count > 0 ? $"{catalog.Unmatched.Count} unmatched Steam listings. See Activity."
            : offline ? "Offline · publishing is disabled." : "Select a mod to inspect it. Check multiple mods to review them together.");
    }

    private async void ProjectChanged(object sender, SelectionChangedEventArgs e)
    {
        var row = Projects.SelectedItem as ProjectRow;
        Inspector.DataContext = row;
        Inspector.Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
        InspectHint.Visibility = row == null ? Visibility.Visible : Visibility.Collapsed;
        DetailsScroll.ScrollToTop();
        UpdateSelection();
        if (row != null) await row.LoadNotesAsync(publisher);
    }

    private static string UpdateCount(int count) => count == 1 ? "1 update" : $"{count} updates";

    private static string PrivateCount(int count) => count == 1 ? "1 private listing" : $"{count} private listings";

    private void UpdateSelection()
    {
        int count = rows.Count(row => row.Included);
        int older = rows.Count(row => row.Included && row.Package.IsOlder && !row.ListingOnly);
        int forced = rows.Count(row => row.ForceBinary);
        int creates = rows.Count(row => row.Included && row.IsNew);
        string selection = creates == 0 ? UpdateCount(count) : creates == count ? PrivateCount(creates)
            : $"{UpdateCount(count - creates)} + {PrivateCount(creates)}";
        SelectionSummary.Text = $"{selection} selected" + (forced == 0 ? "" : $"   ·   Force binary: {forced}") +
            (older == 0 ? "" : $"   ·   {older} older than installed");
        SingleCreate.Visibility = count == 0 && Inspector.DataContext is ProjectRow { IsNew: true } ? Visibility.Visible : Visibility.Collapsed;
        ReviewButton.Content = creates == 0 ? "Review updates…" : "Review uploads…";
        DryRunButton.IsEnabled = ReviewButton.IsEnabled = Clear.IsEnabled = catalogReady && count > 0;
        RetryButton.Visibility = failed.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SelectChangedClick(object sender, RoutedEventArgs e)
    {
        foreach (var row in rows) row.Included = row.Package.State == State.Changed;
    }

    private void ClearClick(object sender, RoutedEventArgs e)
    {
        foreach (var row in rows) row.Included = false;
    }

    private void OpenListingClick(object sender, RoutedEventArgs e)
    {
        if (Inspector.DataContext is not ProjectRow { Package.Listing: { } item }) return;
        try
        {
            Process.Start(new ProcessStartInfo($"https://steamcommunity.com/sharedfiles/filedetails/?id={item.Id}")
            {
                UseShellExecute = true
            });
        }
        catch (Win32Exception ex)
        {
            Log($"Could not open the Workshop link: {ex.Message}");
        }
    }

    private void ChooseImageClick(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "Choose a local Workshop thumbnail",
            Filter = "Images (*.jpg;*.jpeg;*.png)|*.jpg;*.jpeg;*.png"
        };
        if (picker.ShowDialog(this) == true) ((ProjectRow)Inspector.DataContext).SetPreview(picker.FileName);
    }

    private void KeepImageClick(object sender, RoutedEventArgs e) => ((ProjectRow)Inspector.DataContext).SetPreview(null);

    private async void SaveListingClick(object sender, RoutedEventArgs e)
    {
        if (Inspector.DataContext is not ProjectRow { Editable: true } row) return;
        await RunAsync("Saving Workshop metadata…", async () =>
        {
            row.SaveMetadata(publisher.Root);
            var selected = rows.Where(r => r.Included).Select(r => r.Package.Name).ToHashSet();
            await RefreshAsync();
            foreach (var current in rows) current.Included = selected.Contains(current.Package.Name);
            Log($"Saved {row.Package.Name}\\workshop.json. No upload made.");
        }, writes: true);
    }

    private async void VerifyClick(object sender, RoutedEventArgs e)
    {
        await RunAsync("Rechecking recorded uploads…", async () =>
        {
            var receipts = await Task.Run(() => publisher.VerifyAsync([]));
            await RefreshAsync();
            OpenSheet("Upload verification", "Checking pending receipts, staged DLLs, loader flags and saved listings against Steam.",
                receipts.Count == 0 ? "No uploads or matching staged items for this account." : FormatResults(receipts, false));
        }, writes: true);
    }

    private void StageClick(object sender, RoutedEventArgs e)
    {
        StageOptions.Children.Clear();
        bool local = sender == LocalStageButton;
        foreach (var name in publisher.ReleaseNames)
        {
            var option = new CheckBox
            {
                Content = name, IsChecked = true,
                Margin = new Thickness(4, 7, 4, 7)
            };
            option.Checked += ApprovalChanged;
            option.Unchecked += ApprovalChanged;
            StageOptions.Children.Add(option);
        }
        OpenSheet(local ? "Build and stage local sources" : "Stage GitHub releases",
            $"This replaces the selected packages under {publisher.Root}. Source listings are separate. It does not publish to Steam.",
            null, local ? "Build and stage" : "Replace and stage", _ =>
            {
                var names = StageOptions.Children.OfType<CheckBox>().Where(box => box.IsChecked == true)
                    .Select(box => (string)box.Content).ToArray();
                return RunAsync(local ? "Building and staging local sources…" : "Staging GitHub releases…", async () =>
                {
                    SetCatalogReady(false);
                    await Task.Run(() => publisher.StageAsync(names, local, Log));
                    Log("Staging complete. Refreshing projects…");
                    await RefreshAsync();
                }, writes: true);
            });
    }

    private async void SyncLocalClick(object sender, RoutedEventArgs e) =>
        await RunAsync("Comparing installed DLLs, GitHub releases and source history…", async () =>
            ReviewLocalChanges(await Task.Run(publisher.ReviewLocalSyncAsync)));

    private async void RestoreClick(object sender, RoutedEventArgs e)
    {
        await RunAsync("Reading local backups…", async () =>
        {
            LocalSync.RequireGameClosed();
            var backups = publisher.Backups;
            var warnings = new List<string>();
            var history = await Task.Run(() => backups.History(warnings.Add));
            foreach (var warning in warnings) Log(warning);
            if (history.Count == 0)
            {
                OpenSheet("Restore backup", $"No backups for {backups.Mods}.",
                    $"Backups are saved here before sync and restore:\n{backups.Root}\n\n" + string.Join("\n", warnings));
                return;
            }
            StageOptions.Children.Clear();
            foreach (var backup in history)
            {
                var option = new RadioButton
                {
                    Tag = backup, IsChecked = backup == history[0], GroupName = "Snapshots", Margin = new Thickness(4, 7, 4, 7),
                    Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = backup.Label + "\n" +
                        string.Join(", ", backup.Data.Files.Select(f => $"{f.Name} {Inventory.VersionLabel(f.Version)}")) }
                };
                System.Windows.Automation.AutomationProperties.SetName(option, backup.Label);
                StageOptions.Children.Add(option);
            }
            Log($"{history.Count} local backups found.");
            OpenSheet("Restore backup", $"Choose a snapshot to review. Times are local.\n{backups.Root}",
                null, "Review backup", _ =>
                {
                    var snapshot = (LocalBackups.Snapshot)StageOptions.Children.OfType<RadioButton>().Single(b => b.IsChecked == true).Tag;
                    return RunAsync("Verifying saved DLLs…", async () =>
                        ReviewLocalChanges(await Task.Run(() => publisher.ReviewRestore(snapshot.Id))));
                });
        });
    }

    private void ReviewLocalChanges(LocalSync review)
    {
        string title = review.Restoring ? "Restore local DLLs" : "Sync local installation";
        Log($"Local DLLs: {review.Changes.Count} different, {review.Matching} matching, {review.Skipped.Count} skipped.");
        string intro = $"{review.Mods}\nAlready matching: {review.Matching}. Review unchecked entries before selecting them. " +
            "Publisher backs up selected DLLs first. Settings and Steam listings are untouched. Keep VTOL VR closed.";
        if (review.Changes.Count == 0)
        {
            OpenSheet(title, intro, "No verified replacements available.\n\n" + string.Join("\n", review.Skipped));
            return;
        }

        StageOptions.Children.Clear();
        foreach (var change in review.Changes)
        {
            var option = new CheckBox
            {
                Tag = change, IsChecked = change.Preselected, Margin = new Thickness(4, 8, 4, 2),
                Content = new TextBlock { Text = change.Summary, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold }
            };
            System.Windows.Automation.AutomationProperties.SetName(option, (review.Restoring ? "Restore " : "Sync ") + change.Name);
            if (!change.Preselected) option.Foreground = AllowOlder.Foreground;
            option.Checked += ApprovalChanged;
            option.Unchecked += ApprovalChanged;
            StageOptions.Children.Add(option);
            StageOptions.Children.Add(new TextBlock
            {
                Text = $"{change.Code.Summary}\n{change.Git.Summary}",
                Margin = new Thickness(25, 0, 8, 3), Style = (Style)FindResource("Hint")
            });
            StageOptions.Children.Add(new Expander
            {
                Header = "Comparison, source history and hashes", Margin = new Thickness(24, 0, 8, 6),
                Content = new TextBox { Text = change.Details, IsReadOnly = true, MaxHeight = 240, Margin = new Thickness(0, 5, 0, 0) }
            });
        }
        if (review.Skipped.Count > 0)
            StageOptions.Children.Add(new TextBlock { Text = "Skipped\n" + string.Join("\n", review.Skipped),
                Style = (Style)FindResource("Hint"), Margin = new Thickness(4, 12, 4, 0) });
        OpenSheet(title, intro, null, review.Restoring ? "Restore selected" : "Sync selected", approved =>
        {
            var names = StageOptions.Children.OfType<CheckBox>().Where(box => box.IsChecked == true)
                .Select(box => ((LocalSync.Change)box.Tag).Name).ToArray();
            return RunAsync("Backing up and verifying local DLLs…", async () =>
            {
                var saved = await Task.Run(() => review.Apply(names, approved));
                string summary = $"{(review.Restoring ? "Restored" : "Synced")} and verified {names.Length} local {(names.Length == 1 ? "DLL" : "DLLs")}.";
                string details = $"Previous DLLs saved in:\n{publisher.Backups.Folder(saved.Id)}\n\n" +
                    string.Join("\n", review.Changes.Where(c => names.Contains(c.Name))
                        .Select(c => $"{c.Name}   {Inventory.VersionLabel(c.Target)}   SHA-256: {c.After[..12]}"));
                try { await RefreshAsync(); }
                catch (Exception ex) { details += $"\n\nCatalog refresh failed: {ex.Message}"; }
                Log(summary);
                OpenSheet(review.Restoring ? "Local restore complete" : "Local sync complete", summary, details);
            }, writes: true);
        });
    }

    private async void DryRunClick(object sender, RoutedEventArgs e) => await PrepareSelectionAsync(dryRun: true);
    private async void ReviewClick(object sender, RoutedEventArgs e) => await PrepareSelectionAsync(dryRun: false);
    private async void CheckNewClick(object sender, RoutedEventArgs e) => await PrepareCreateAsync(dryRun: true);
    private async void CreateClick(object sender, RoutedEventArgs e) => await PrepareCreateAsync(dryRun: false);

    private Task PrepareSelectionAsync(bool dryRun) => RunAsync("Preparing selected uploads…", () =>
        PrepareAsync(rows.Where(row => row.Included && row.Editable).ToArray(), dryRun));

    private Task PrepareCreateAsync(bool dryRun) => Inspector.DataContext is ProjectRow { IsNew: true } row
        ? RunAsync("Checking private listing…", () => PrepareAsync([row], dryRun)) : Task.CompletedTask;

    private async Task PrepareAsync(ProjectRow[] targets, bool dryRun)
    {
        await Task.WhenAll(targets.Select(row => row.LoadNotesAsync(publisher)));
        var requests = targets.Select(row => Publisher.Normalize(row.BuildRequest(), allowOlder: true)).ToArray();
        bool older = requests.Any(request => !request.ListingOnly && request.Package.IsOlder);
        int creates = requests.Count(request => request.Create);
        int updates = requests.Length - creates;
        // Inspection must be possible without consenting to a rollback.
        await ValidateAsync(requests, allowOlder: true, showResults: dryRun);
        if (dryRun) return;

        string action = creates == 0 ? $"Publish {UpdateCount(updates)}" :
            updates == 0 ? $"Create {PrivateCount(creates)}" : $"Submit {requests.Length} uploads";
        string intent = creates == 0 ? "Update existing Workshop items. Unlisted fields will not change."
            : $"Create {PrivateCount(creates)}" + (updates == 0 ? "." : $" and submit {UpdateCount(updates)} to existing listings.");
        OpenSheet("Review uploads", $"{Account.Text}\n{intent}", ReviewText(targets, requests), action, approved =>
            RunAsync("Publishing to Steam…", () => PublishAsync(requests, approved), writes: true), older);
    }

    private static string ReviewText(ProjectRow[] targets, Request[] requests)
    {
        var text = new StringBuilder();
        for (int i = 0; i < requests.Length; i++)
        {
            var request = requests[i];
            var row = targets[i];
            var package = request.Package;
            if (i > 0) text.AppendLine().AppendLine("──────────────────────────────────────────").AppendLine();
            text.AppendLine($"{i + 1}.  {package.Name}   ·   {(request.Create ? "NEW PRIVATE ITEM" : $"Workshop {row.IdText}")}");
            if (package.Listing is { } item) text.AppendLine($"{item.Title}   ·   {item.Visibility}");
            if (request.ListingOnly) text.AppendLine("Listing only · no files or loader settings will be replaced.");
            else
            {
                if (request.ForceBinary)
                    text.AppendLine($"Force binary update · replace Workshop files and write DllHash: {package.Md5}");
                text.AppendLine($"Staged: {row.Staged}   /   Installed: {package.Installed?.ToString() ?? "—"}");
                if (package.IsOlder) text.AppendLine("WARNING: This release is older than your installed build.");
            }
            if (row.HasNotice) text.AppendLine(row.Notice);
            if (request.Title != null) text.AppendLine($"Title: {request.Title}");
            if (request.Visibility != null) text.AppendLine($"Visibility: {request.Visibility}");
            if (request.Preview != null) text.AppendLine($"Thumbnail: {request.Preview}");
            if (request.Tags != null) text.AppendLine("Tags: " + (request.Tags.Length == 0 ? "Remove all" : string.Join(", ", request.Tags)));
            if (request.Description != null) text.AppendLine("Description:").AppendLine(request.Description);
            text.AppendLine().AppendLine("Change notes:").AppendLine(request.Notes);
        }
        return text.ToString();
    }

    private async Task ValidateAsync(Request[] requests, bool allowOlder, bool showResults)
    {
        var receipts = await Task.Run(() => publisher.PublishAsync(requests, true, allowOlder, Log));
        if (showResults)
        {
            var results = FormatResults(receipts, dryRun: true);
            Log("Dry run complete. No uploads made.");
            OpenSheet("Dry run complete", "No uploads made. Final plain-text change notes are included below.",
                results + Environment.NewLine + string.Join("\n\n", requests.Select(request => $"{request.Package.Name}\n{request.Notes}")));
        }
        else Log("Checks passed. Review the changes before publishing.");
    }

    private async Task PublishAsync(Request[] requests, bool allowOlder)
    {
        failed.Clear();
        SetCatalogReady(false);
        var receipts = await Task.Run(() => publisher.PublishAsync(requests, false, allowOlder, Log));
        var results = FormatResults(receipts, dryRun: false);
        foreach (var receipt in receipts.Where(result => !result.Verified))
        {
            var request = requests.First(r => r.Package.Name == receipt.Name);
            if (!request.Create) failed[receipt.Name] = request;
        }
        string summary = $"{receipts.Count(r => r.Verified)} of {requests.Length} verified.";
        if (failed.Count > 0) summary += " Retry failed will scan again before review.";
        try
        {
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            results += $"\nRefresh failed: {ex.Message}\nRefresh before continuing.";
            Log(results);
        }
        Log(summary);
        OpenSheet("Publishing results", summary, results);
    }

    private string FormatResults(IReadOnlyList<Receipt> receipts, bool dryRun)
    {
        var text = new StringBuilder();
        foreach (var receipt in receipts)
        {
            var outcome = !receipt.Verified ? "NOT VERIFIED" : dryRun ? "READY" : "VERIFIED";
            var id = receipt.Id is { } value ? $"  ·  #{value}" : "";
            text.AppendLine($"{outcome}   {receipt.Name}{id}").AppendLine(receipt.Message).AppendLine();
        }
        var results = text.ToString();
        activity.Append(results);
        return results;
    }

    private async void RetryClick(object sender, RoutedEventArgs e)
    {
        await RunAsync("Rechecking failed updates…", async () =>
        {
            await RefreshAsync();
            // A timed-out update may have succeeded. Skip changed targets and replaced local builds.
            var eligible = rows.Where(row => row.CanUpdate && failed.TryGetValue(row.Package.Name, out var original)
                && row.Package.State == original.Package.State && row.Package.SameRevision(original.Package)).ToArray();
            foreach (var row in eligible)
            {
                row.ForceBinary = failed[row.Package.Name].ForceBinary;
                row.Included = true;
            }
            Log($"{eligible.Length} of {failed.Count} failed updates remain eligible for retry.");
            if (eligible.Length > 0) await PrepareAsync(eligible, dryRun: false);
        });
    }

    private void ActivityClick(object sender, RoutedEventArgs e)
    {
        OpenSheet("Activity", "Current session · staging, checks and publishing results", activity.ToString());
        DialogText.ScrollToEnd();
    }

    private void OpenSheet(string title, string intro, string? details, string? action = null,
        Func<bool, Task>? proceed = null, bool older = false)
    {
        Workspace.IsEnabled = false;
        proceedAction = proceed;
        DialogTitle.Text = title;
        DialogIntro.Text = intro;
        DialogText.Text = details ?? "";
        DialogText.Visibility = details == null ? Visibility.Collapsed : Visibility.Visible;
        StageScroll.Visibility = details == null ? Visibility.Visible : Visibility.Collapsed;
        OlderPrompt.Text = "I approve releases older than my installed builds.";
        AllowOlder.Visibility = older ? Visibility.Visible : Visibility.Collapsed;
        AllowOlder.IsChecked = false;
        Proceed.Content = action;
        Proceed.Visibility = action == null ? Visibility.Collapsed : Visibility.Visible;
        Dismiss.Content = action == null ? "Close" : "Cancel";
        Overlay.Visibility = Visibility.Visible;
        UpdateApproval();
        DialogText.ScrollToHome();
        Dismiss.Focus();
    }

    private void ApprovalChanged(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { Tag: LocalSync.Change }) AllowOlder.IsChecked = false;
        UpdateApproval();
    }

    private void UpdateApproval()
    {
        if (StageScroll.Visibility == Visibility.Visible)
        {
            var selected = StageOptions.Children.OfType<CheckBox>().Where(box => box.IsChecked == true);
            var changes = selected.Select(box => box.Tag).OfType<LocalSync.Change>();
            bool review = changes.Any(c => !c.Preselected);
            if (review)
            {
                bool downgrade = changes.Any(c => c.Downgrade);
                bool unreleased = changes.Any(c => c.Unreleased);
                OlderPrompt.Text = (downgrade, unreleased) switch
                {
                    (true, true) => "I approve downgrades and replacing builds with unreleased changes.",
                    (true, false) => "I approve downgrading the selected newer local builds.",
                    (false, true) => "I approve replacing local DLLs with unreleased changes.",
                    _ => "I reviewed the differences and approve replacing these DLLs."
                };
            }
            AllowOlder.Visibility = review ? Visibility.Visible : Visibility.Collapsed;
            Proceed.IsEnabled = (selected.Any() || StageOptions.Children.OfType<RadioButton>().Any(b => b.IsChecked == true))
                && (!review || AllowOlder.IsChecked == true);
        }
        else Proceed.IsEnabled = AllowOlder.Visibility != Visibility.Visible || AllowOlder.IsChecked == true;
    }

    private async void ProceedClick(object sender, RoutedEventArgs e)
    {
        var action = proceedAction!;
        bool approved = AllowOlder.Visibility == Visibility.Visible && AllowOlder.IsChecked == true;
        CloseSheet();
        await action(approved);
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !Overlay.IsVisible) return;
        CloseSheet();
        e.Handled = true;
    }

    private void DismissClick(object sender, RoutedEventArgs e) => CloseSheet();
    private void CloseSheet()
    {
        proceedAction = null;
        Overlay.Visibility = Visibility.Collapsed;
        Workspace.IsEnabled = true;
    }
}
