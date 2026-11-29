using System.Text.Json;
using UPSGuard.Core.Config;
using UPSGuard.Core.Telegram;

namespace UPSGuard.Tests;

public class PermissionTests
{
    private static TelegramConfig Telegram() => new()
    {
        ChatId = "111",
        OwnerId = "111",
        Users = new Dictionary<string, JsonElement>
        {
            ["222"] = JsonSerializer.SerializeToElement(new[] { "viewer" }),
            ["333"] = JsonSerializer.SerializeToElement("operator"),
            ["444"] = JsonSerializer.SerializeToElement(new[] { "status", "sound" }),
        },
    };

    [Fact]
    public void Owner_gets_every_right()
    {
        var rights = Permissions.RightsFor(Telegram(), 111);
        Assert.NotNull(rights);
        Assert.Contains("power", rights!);
        Assert.Contains("exec", rights!);
    }

    [Fact]
    public void Viewer_preset_grants_view_only()
    {
        var rights = Permissions.RightsFor(Telegram(), 222);
        Assert.NotNull(rights);
        Assert.Contains("view", rights!);
        Assert.DoesNotContain("power", rights!);
    }

    [Fact]
    public void Operator_preset_includes_audio_but_not_power()
    {
        var rights = Permissions.RightsFor(Telegram(), 333)!;
        Assert.Contains("audio", rights);
        Assert.Contains("remote", rights);
        Assert.DoesNotContain("power", rights);
        Assert.DoesNotContain("exec", rights);
    }

    [Fact]
    public void Aliases_map_natural_words_to_rights()
    {
        var rights = Permissions.RightsFor(Telegram(), 444)!;
        Assert.Contains("view", rights);
        Assert.Contains("audio", rights);
        Assert.Equal(2, rights.Count);
    }

    [Fact]
    public void Strangers_get_nothing()
    {
        Assert.Null(Permissions.RightsFor(Telegram(), 999));
    }

    [Fact]
    public void Owner_falls_back_to_chat_id()
    {
        var telegram = new TelegramConfig { ChatId = "555", OwnerId = "" };
        Assert.Equal(555, Permissions.OwnerId(telegram));
        Assert.NotNull(Permissions.RightsFor(telegram, 555));
    }
}
