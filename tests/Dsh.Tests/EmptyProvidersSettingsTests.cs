using Dsh.Boot;

namespace Dsh.Tests;

/**
 * 空 providers 段是合法配置: 客户端 provider 由"缺失才补"落盘, 删掉全部条目后
 * 文件里就会剩下一个空段, 宿主仍要能起来并把写入落在空段上。
 */
public sealed class EmptyProvidersSettingsTests
{
    private static readonly string[] EmptyForms =
    [
        "providers:\n",
        "providers: {}\n",
        "providers:\n  \n",
    ];

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void EmptyProvidersSection_LoadsAsAnEmptyMap(int form)
    {
        var root = TempTree.CreateDirectory("empty-providers");
        try
        {
            var home = HarnessHome.Resolve(root);
            Directory.CreateDirectory(home.Root);
            File.WriteAllText(home.SettingsFile, EmptyForms[form]);
            var settings = HarnessSettings.Load(home);
            Assert.NotNull(settings.Providers);
            Assert.Empty(settings.Providers);
            Assert.Null(settings.ResolveProvider("deepseek-ly"));
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact]
    public void ClientProvider_CanBeFilledIntoAnEmptyProvidersSection()
    {
        var root = TempTree.CreateDirectory("empty-providers-write");
        try
        {
            var home = HarnessHome.Resolve(root);
            Directory.CreateDirectory(home.Root);
            File.WriteAllText(home.SettingsFile, "# 保留这句注释\nproviders:\n");
            Assert.True(HarnessSettings.Update(home, settings =>
            {
                settings.Providers["relay"] = new ProviderSettings
                {
                    Type = "openai-compatible",
                    Options = new ProviderOptions { BaseUrl = "https://relay.example/v1", ApiKey = "sk-test" },
                };
                return true;
            }));
            var reloaded = HarnessSettings.Load(home);
            Assert.Equal("sk-test", reloaded.ResolveProvider("relay")!.Options!.ApiKey);
            Assert.Contains("# 保留这句注释", File.ReadAllText(home.SettingsFile), StringComparison.Ordinal);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }
}
