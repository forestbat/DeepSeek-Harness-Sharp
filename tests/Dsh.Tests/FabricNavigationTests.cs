using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dsh.Gui.Services;
using Dsh.Gui.ViewModels;
using Dsh.Gui.Views;

namespace Dsh.Tests;

[Collection(GuiSerialCollection.CollectionName)]
public sealed class FabricNavigationTests
{
    [Fact]
    public async Task MachinesPage_KeepsOneNativeConsoleAcrossTabChangesAndReopening()
        => await HeadlessGui.RunAsync(async () =>
        {
            await using var environment = await GuiTestEnvironment.CreateAsync();
            var preferences = new GuiSettings(environment.App.Home);
            preferences.Save(preferences.Load() with { CloseAction = GuiSettings.CloseQuit });
            var window = new MainWindow(environment.App, await environment.OpenChatAsync());
            var viewModel = window.ViewModel!;
            var workspace = viewModel.Workspace;
            var originalClient = workspace.Fleet.Client;
            try
            {
                var error = Assert.Throws<ArgumentException>("id", () => viewModel.Workbench.RegisterPage(
                    WorkspacePages.Machines, "Replacement", _ => new TextBlock { Text = "Replacement page" }));
                Assert.Contains(WorkspacePages.Machines, error.Message);
                window.Show();
                Render(window);
                var navigation = window.GetVisualDescendants().OfType<SidebarView>().Single()
                    .GetVisualDescendants().OfType<Button>()
                    .Where(button => button.CommandParameter is WorkspacePageEntry).ToArray();
                Assert.Equal([WorkspacePages.Files, WorkspacePages.Git, WorkspacePages.Machines, WorkspacePages.Mesh],
                    navigation.Select(button => Assert.IsType<WorkspacePageEntry>(button.CommandParameter).Id));

                var machinesEntry = navigation.Single(button => button.CommandParameter is WorkspacePageEntry { Id: WorkspacePages.Machines });
                Assert.Equal("机器", Assert.IsType<WorkspacePageEntry>(machinesEntry.CommandParameter).Label);
                var openMachines = machinesEntry.Command;
                Assert.NotNull(openMachines);
                openMachines.Execute(machinesEntry.CommandParameter);
                Render(window);
                Assert.Same(machinesEntry.CommandParameter, workspace.ActivePage);
                var tabs = MachinesTabs(window);
                Assert.Equal(["机器管理", "跨机协作"], tabs.Items.OfType<TabItem>().Select(tab => Assert.IsType<string>(tab.Header)));
                var machinesPage = Assert.IsType<MachinesPageViewModel>(tabs.DataContext);
                Assert.Equal(0, tabs.SelectedIndex);
                Assert.Same(workspace.Machines, VisibleView<MachinesView>(tabs).DataContext);

                tabs.SelectedIndex = 1;
                Render(window);
                Assert.Equal(1, machinesPage.SelectedTabIndex);
                var nativeView = VisibleView<FabricView>(tabs);
                var console = Assert.IsType<FabricViewModel>(nativeView.DataContext);
                Assert.Equal(environment.App.Home.FabricPath, console.StateDirectory);
                var connect = nativeView.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "连接"));
                Assert.Same(console.ConnectCommand, connect.Command);
                var directory = Path.Combine(environment.App.Home.Root, "native-runtime");
                StateDirectoryBox(nativeView).SetCurrentValue(TextBox.TextProperty, directory);
                Assert.Equal(directory, console.StateDirectory);

                machinesPage.SelectedTabIndex = 0;
                Render(window);
                Assert.Equal(0, tabs.SelectedIndex);
                Assert.False(nativeView.IsAttachedToVisualTree() && nativeView.IsEffectivelyVisible);
                Assert.Same(workspace.Machines, VisibleView<MachinesView>(tabs).DataContext);
                tabs.SelectedIndex = 1;
                Render(window);
                Assert.Same(console, VisibleView<FabricView>(tabs).DataContext);
                Assert.Same(originalClient, workspace.Fleet.Client);

                var shownConsole = VisibleView<FabricView>(tabs);
                viewModel.ShowChatCommand.Execute(null);
                Render(window);
                Assert.False(shownConsole.IsAttachedToVisualTree() && shownConsole.IsEffectivelyVisible);
                openMachines.Execute(machinesEntry.CommandParameter);
                Render(window);
                Assert.Same(console, VisibleView<FabricView>(MachinesTabs(window)).DataContext);

                viewModel.ShowDashboardCommand.Execute(null);
                Render(window);
                Assert.False(shownConsole.IsAttachedToVisualTree());
                openMachines.Execute(machinesEntry.CommandParameter);
                Render(window);
                var reopened = MachinesTabs(window);
                Assert.Equal(1, reopened.SelectedIndex);
                var consoleView = VisibleView<FabricView>(reopened);
                Assert.Same(console, consoleView.DataContext);
                Assert.Equal(directory, StateDirectoryBox(consoleView).Text);
                Assert.Same(originalClient, workspace.Fleet.Client);
            }
            finally
            {
                window.Close();
                await viewModel.DisposeAsync();
                Dispatcher.UIThread.RunJobs();
            }

            Assert.Null(workspace.PageContent);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<FabricView>(), view => view.IsAttachedToVisualTree());
        });

    private static TabControl MachinesTabs(MainWindow window) => window.GetVisualDescendants()
        .OfType<TabControl>().Single(tabs => tabs.DataContext is MachinesPageViewModel);

    private static T VisibleView<T>(Control parent) where T : Control => parent.GetVisualDescendants()
        .OfType<T>().Single(view => view.IsEffectivelyVisible);

    private static TextBox StateDirectoryBox(FabricView view) => view.GetVisualDescendants().OfType<TextBox>()
        .Single(box => AutomationProperties.GetName(box) == "Fabric 状态目录");

    private static void Render(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.CaptureRenderedFrame()?.Dispose();
    }
}
