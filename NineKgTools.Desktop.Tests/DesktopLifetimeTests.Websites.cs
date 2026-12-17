using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Websites;
using NineKgTools.Desktop.ViewModels.Dialogs;
using NineKgTools.Desktop.ViewModels.Pages;
using NineKgTools.Desktop.Views.Dialogs;
using NineKgTools.Desktop.Views.Pages;
using Xunit;

namespace NineKgTools.Desktop.Tests;

public partial class DesktopLifetimeTests
{
    [Fact]
    public Task FourthWebsite_SharedSettingsAndOptionsValidateBeforeApproval() =>
        RunDesktopAsync(async (root, folder, ct) =>
        {
            var websites = root.GetRequiredService<ScopedOperation<WebsiteService>>();
            var config = root.GetRequiredService<Config>();
            var site = ExampleWebsite.Site;
            Assert.DoesNotContain(site.Name, websites.Run(service => service.EnabledCatalog.Names));
            var copy = config.Website.Copy();
            var card = new WebsiteCardViewModel(site, copy, () => { });
            card.Enabled = true;
            Assert.True(site.IsEnabled(copy));
            Assert.False(site.IsEnabled(config.Website));
            config.Website = copy;
            config.Website.Bangumi.ApiKey = "test-key";
            var settings = root.GetRequiredService<WebsitesViewModel>();
            Assert.Equal(["DLsite", "Bangumi", "Steam", site.Name], settings.Sites.Select(s => s.Name));
            Assert.Contains(settings.PriorityRows.Single(r => r.Category == TopCategory.Audio).AddableSites,
                s => s.Name == site.Name);
            Assert.Contains(settings.PriorityRows.Single(r => r.Category == TopCategory.Video).OtherSites,
                s => s.Name == site.Name && !s.IsAddable);

            var window = new Window { Width = 1140, Height = 960, Content = new WebsitesPage { DataContext = settings } };
            window.Show();
            try
            {
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background, ct);
                var controls = window.GetVisualDescendants().ToList();
                Assert.Contains(controls.OfType<TextBlock>(), t => t.Text == site.Name);
                Assert.Contains(controls.OfType<TextBlock>(), t => t.Text?.Contains(site.IdExample) == true);
                Assert.Contains(controls.OfType<TextBlock>(), t => t.Text == "使用 Selenium 抓取评分");
                Assert.Contains(controls.OfType<TextBox>(), t => t.Text == "test-key");
                Assert.Contains(controls.OfType<ComboBox>(), c => c.SelectedValue as string == "schinese");

                var file = Path.Combine(folder, "example.mp3");
                await File.WriteAllTextAsync(file, "fixture", ct);
                var restricted = new IdentificationOptionsDialogContext(file, new IdentificationOptions
                {
                    WebsitePriorityOverride = ["Missing"], AutoAddToDatabase = false
                }, websites.Run(service => service.EnabledCatalog), true);
                var selection = restricted.PriorityChoices.Single(c => c.IsSelected);
                Assert.Contains("不可用", selection.DisplayName);
                Assert.Equal(["Missing"], restricted.BuildOptions()!.WebsitePriorityOverride);
                selection.IsSelected = false;
                Assert.Null(restricted.BuildOptions()!.WebsitePriorityOverride);
                restricted.ResetCommand.Execute(null);
                Assert.True(selection.IsSelected);
                Assert.False(restricted.BuildOptions()!.AutoAddToDatabase);

                var options = new IdentificationOptionsDialogContext(file, IdentificationOptions.CreateManual("exampleaudio", ""),
                    websites.Run(service => service.EnabledCatalog), false);
                window.Content = new IdentificationOptionsDialog { DataContext = options };
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background, ct);
                Assert.Equal(site.Name, options.PreferredWebsite);
                Assert.Equal(site.IdFormat, options.IdFormat);
                Assert.Contains(window.GetVisualDescendants().OfType<TextBox>(), box => box.PlaceholderText == site.IdExample);
                options.WebsiteSpecificId = "bad";
                Assert.Null(options.BuildOptions());
                Assert.Contains(site.IdExample, options.ErrorMessage);
                options.WebsiteSpecificId = null;
                options.NewWebsiteName = site.Name;
                options.NewWebsiteId = "bad";
                options.AddWebsiteIdCommand.Execute(null);
                Assert.Empty(options.WebsiteIds);
                options.NewWebsiteId = " EA-123 ";
                options.AddWebsiteIdCommand.Execute(null);
                var valid = Assert.IsType<IdentificationOptions>(options.BuildOptions());
                Assert.Null(options.ErrorMessage);
                var files = root.GetRequiredService<ScopedOperation<FilesService>>();
                var match = Assert.IsType<IdentificationOutcome.Matched>(
                    await files.RunAsync(service => service.IdentifyAsync(file, valid, cancellationToken: ct)));
                var id = await files.RunAsync(service => service.CommitAsync(match.Draft, ct));
                var saved = await root.GetRequiredService<ScopedOperation<MediaService>>().LoadEditAsync(id);
                Assert.Equal("Example album EA-123", saved!.Draft.Title);
                site.SetEnabled(config.Website, false);
                Assert.IsType<IdentificationOutcome.Unavailable>(await files.RunAsync(service =>
                    service.IdentifyAsync(file, valid, cancellationToken: ct)));
            }
            finally { window.Close(); }
        }, services => services.AddScoped<IWebsite, ExampleWebsite>());
}
