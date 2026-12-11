using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VaultSync.Core.Config;
using VaultSync.Core.Models;
using VaultSync.Core.Repositories;
using VaultSync.UI;
using VaultSync.UI.Services;
using VaultSync.UI.ViewModels;
using VaultSync.UI.Views;

// Native desktop backend, not Avalonia.Headless. Only isolated fixture data.
static class Acceptance
{
    static readonly List<object> Results = [];
    static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    [STAThread]
    static int Main(string[] args)
    {
        Require(args.Length == 2, "Expected fixture root and evidence directory");
        var root = Path.GetFullPath(args[0]);
        var evidence = Path.GetFullPath(args[1]);
        Require(!Directory.Exists(root), "Fixture root must be new");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(evidence);
        Environment.SetEnvironmentVariable("VAULTSYNC_CONFIG_DIR", Path.Combine(root, "config"));
        using var configScope = AppConfigStore.UseDirectoryForTests(Path.Combine(root, "config"));
        var config = new AppConfig { DbPath = Path.Combine(root, "fixture.db"), ProjectsRoot = Path.Combine(root, "sources") };
        config.Advanced.CheckUpdates = false;
        config.Advanced.CrashReportAssistanceEnabled = false;
        config.Backups.EnableAutoBackups = false;
        config.Backups.EnableMetadataSync = false;
        Directory.CreateDirectory(config.ProjectsRoot!);
        var local = Directory.CreateDirectory(Path.Combine(config.ProjectsRoot!, "Local")).FullName;
        var restored = Directory.CreateDirectory(Path.Combine(config.ProjectsRoot!, "Restored")).FullName;
        AppConfigStore.Save(config);
        var repo = new SqliteRepository(config.DbPath!);
        repo.EnsureSchema();
        int remoteId = repo.AddProject(new Project { Name="Remote acceptance", RootPath="", Preset="generic", IsImported=true, NeedsRestore=true });
        int localId = repo.AddProject(new Project { Name="Local acceptance", RootPath=local, Preset="generic" });
        int groupId = repo.AddProject(new Project { Name="Grouped acceptance", RootPath=restored, Preset="generic", IsImported=true });
        var group = repo.CreateProjectGroup("Acceptance group");
        Require(repo.SetProjectGroup(groupId, group.Id), "group setup failed");
        var localization = new LocalizationService();
        LocalizationProvider.Initialize(localization);
        AppBuilder.Configure<App>().UsePlatformDetect().SetupWithoutStarting();
        int status = 1;
        using var done = new CancellationTokenSource();
        Dispatcher.UIThread.Post(async () =>
        {
            Window? window = null;
            try
            {
                window = new Window { Width = 1200, Height = 800, Title = "VaultSync native acceptance" };
                var vm = new ProjectsViewModel();
                await vm.RefreshAsync(true);
                Require(vm.Projects.Count == 3, "expected exactly three registered fixtures");
                var view = new ProjectsView { DataContext = vm };
                window.Content = view;
                window.Show();
                foreach (var lang in new[] { "en", "it", "ar" })
                {
                    Require(localization.SetLanguage(lang), "language load failed");
                    vm.RefreshLocalization();
                    foreach (bool compact in new[] { false, true })
                    {
                        ThemeManager.ApplyCompactLayout(compact);
                        vm.ProjectFolders.Single(x => x.Id == group.Id).IsExpanded = true;
                        await Settle();
                        var card = view.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "ProjectList");
                        var details = view.GetVisualDescendants().OfType<Border>().Single(x => x.Name == "ProjectDetailsCard");
                        var remote = vm.Projects.Single(x => x.ProjectId == remoteId);
                        card.Selection.Select(card.Items.IndexOf(remote));
                        await Settle();
                        Require(ReferenceEquals(vm.SelectedProject, remote), "remote card selection lost");
                        Require(remote.IsImported && !remote.IsLocalSourceAvailable, "remote origin/source lost");
                        Require(VisibleTexts(card, remote).Count(t => t == remote.ImportLabel) == 1, "remote card badge missing/duplicated");
                        Require(VisibleTexts(details, remote).Contains(remote.ImportDescription), "remote detail explanation missing");
                        Require(!vm.OpenFolderCommand.CanExecute(null) && !vm.TakeSnapshotCommand.CanExecute(null), "unavailable-source actions enabled");
                        var localTexts = VisibleTexts(card, vm.Projects.Single(x => x.ProjectId == localId));
                        Require(localTexts.Contains("Local acceptance") && localTexts.All(t => t != remote.ImportLabel), "local card missing or falsely labelled imported");
                        var grouped = vm.Projects.Single(x => x.ProjectId == groupId);
                        Require(VisibleTexts(view, grouped).Count(t => t == grouped.ImportLabel) == 1, "grouped compact row missing/duplicated origin");
                        await Save(window, evidence, $"projects-{lang}-{compact}-missing");
                        var groupList = view.GetVisualDescendants().OfType<ListBox>().Single(x => x.ItemsSource == vm.ProjectFolders.Single(f => f.Id == group.Id).Projects);
                        groupList.Selection.Select(groupList.Items.IndexOf(grouped));
                        await Settle();
                        Require(ReferenceEquals(vm.SelectedProject, grouped), "grouped row selection lost");
                        Require(grouped.IsImported && grouped.IsLocalSourceAvailable, "restored origin/source lost");
                        Require(VisibleTexts(details, grouped).Contains(grouped.ImportDescription), "restored detail explanation missing");
                        Require(vm.OpenFolderCommand.CanExecute(null) && vm.TakeSnapshotCommand.CanExecute(null), "restored actions unavailable");
                        await Save(window, evidence, $"projects-{lang}-{compact}-restored");
                        Results.Add(new { issue=784, lang, compact, result="passed", remoteId, localId, groupId });
                    }
                }
                var shell = (AppViewModel)RuntimeHelpers.GetUninitializedObject(typeof(AppViewModel));
                var store = StaticAppConfigStore.Instance;
                var guide = new GuideViewModel(shell, store, new SqliteRepositoryFactory(store));
                foreach (var lang in new[] { "en", "it", "ar" })
                foreach (int width in new[] { 600, 900, 1200 })
                {
                    Require(localization.SetLanguage(lang), "guide language load failed");
                    guide.ReapplyLocalization();
                    await Task.WhenAll(Task.Run(guide.RefreshAsync), Task.Run(guide.RefreshAsync));
                    window.Width = width;
                    var g = new GuideView { DataContext = guide };
                    window.Content = g;
                    await Settle();
                    CheckGuide(g, guide);
                    var scroll = g.GetVisualDescendants().OfType<ScrollViewer>().First();
                    scroll.Offset = new Vector(0, scroll.Extent.Height);
                    await Settle();
                    CheckGuide(g, guide);
                    await Save(window, evidence, $"guide-{lang}-{width}-bottom");
                    scroll.Offset = new Vector(0,0);
                    await Settle();
                    await Save(window, evidence, $"guide-{lang}-{width}-top");
                    window.Content = view;
                    await Settle();
                    window.Content = g;
                    await Settle();
                    CheckGuide(g, guide);
                    Results.Add(new { issue=873, lang, width, result="passed" });
                }
                File.WriteAllText(Path.Combine(evidence,"native-view-results.json"), JsonSerializer.Serialize(Results,new JsonSerializerOptions{WriteIndented=true}));
                status=0;
            }
            catch(Exception ex) {
                Console.Error.WriteLine(ex);
                if (window is not null) {
                    try { await Save(window, evidence, "failure"); } catch(Exception captureError) { Console.Error.WriteLine(captureError); }
                }
            }
            finally { window?.Close(); done.Cancel(); }
        });
        Dispatcher.UIThread.MainLoop(done.Token);
        return status;
    }

    static string?[] VisibleTexts(Control root, object vm) =>
        root.GetVisualDescendants().OfType<TextBlock>().Where(t => ReferenceEquals(t.DataContext,vm) && t.IsEffectivelyVisible && t.Bounds.Width>0 && t.Bounds.Height>0).Select(t=>t.Text).ToArray();
    static async Task Settle()
    {
        await Task.Delay(200);
        await Dispatcher.UIThread.InvokeAsync(()=>{},DispatcherPriority.Background);
    }
    static async Task Save(Window window, string dir, string name)
    {
        await Settle();
        var size = PixelSize.FromSize(window.Bounds.Size,1);
        Require(size.Width>0 && size.Height>0,"empty render bounds");
        using var bitmap = new RenderTargetBitmap(size, new Vector(96,96));
        bitmap.Render(window);
        using var output = File.Create(Path.Combine(dir,name+".png"));
        bitmap.Save(output, PngBitmapEncoderOptions.Default);
    }
    static void CheckGuide(GuideView view, GuideViewModel guide)
    {
        var topics=view.FindControl<ItemsControl>("GuideTopicsItems")!;
        var terms=view.FindControl<ItemsControl>("GuideTermsItems")!;
        Require(topics.ItemsPanelRoot?.Children.Count==5 && terms.ItemsPanelRoot?.Children.Count==7,"wrong realized guide counts");
        var texts=topics.GetVisualDescendants().OfType<TextBlock>().Select(t=>t.Text).ToArray();
        Require(texts.Where(t=>t is "1" or "2" or "3" or "4" or "5").SequenceEqual(new[]{"1","2","3","4","5"}),"duplicate guide step numbers");
        foreach(var t in guide.Topics) Require(texts.Count(x=>x==t.Title)==1,"duplicate or missing guide title");
        Require(topics.GetVisualDescendants().OfType<Button>().Count()==5,"wrong guide action count");
    }
}
