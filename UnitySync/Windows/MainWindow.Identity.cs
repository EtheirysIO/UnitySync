using System.Numerics;
using Dalamud.Bindings.ImGui;
using phys1ksUI;
using UnitySync.Clients;

namespace UnitySync.Windows;

/// <summary>
/// Who you are on each connected client, above the people list: the client's chip, your name there, your UID (click
/// to copy), and how many are online on that server. One slim line per client, in the client order.
/// </summary>
internal sealed partial class MainWindow
{
    private void DrawIdentities()
    {
        var any = false;
        foreach (var kind in config.Priority)
        {
            var client = hub.Get(kind);
            if (!client.CanAct || client.Snapshot.Uid is not { Length: > 0 })
                continue;
            DrawIdentity(kind, client.Snapshot);
            any = true;
        }
        if (any)
            W.Spacer();
    }

    private void DrawIdentity(SyncClientKind kind, ClientSnapshot s)
    {
        var dl = ImGui.GetWindowDrawList();
        var rowH = Theme.S(24f);
        var min = ImGui.GetCursorScreenPos();
        var width = W.Avail();
        var cy = min.Y + rowH * 0.5f;
        var color = ClientColor(kind);

        var x = min.X + Theme.S(2f);
        x += W.DrawChip(dl, new Vector2(x, cy), kind.Letter(), color) + Theme.S(8f);

        // Right: users online on that server.
        var online = s.OnlineUsers > 0 ? $"{s.OnlineUsers:N0} online" : string.Empty;
        float onlineW;
        using (Fonts.Small.Push())
            onlineW = online.Length > 0 ? ImGui.CalcTextSize(online).X : 0f;
        var right = min.X + width;
        if (online.Length > 0)
        {
            using (Fonts.Small.Push())
            {
                var h = ImGui.GetTextLineHeight();
                dl.AddText(new Vector2(right - onlineW, cy - h * 0.5f), Theme.U32(Theme.Dim), online);
            }
        }

        // Name in the client's color, then the UID (when it differs) in gray.
        var uid = s.Uid!;
        var name = string.IsNullOrEmpty(s.DisplayName) ? uid : s.DisplayName!;
        var room = right - onlineW - Theme.S(10f) - x;
        float nameW;
        using (Fonts.Title.Push())
        {
            nameW = System.MathF.Min(ImGui.CalcTextSize(name).X, room);
            var h = ImGui.GetTextLineHeight();
            dl.PushClipRect(new Vector2(x, min.Y), new Vector2(x + room, min.Y + rowH), true);
            dl.AddText(new Vector2(x, cy - h * 0.5f), Theme.U32(color), name);
            dl.PopClipRect();
        }
        var uidX = x + nameW + Theme.S(8f);
        if (name != uid && uidX < x + room)
            RowText(dl, min, rowH, uidX, uid, Theme.Faint, x + room - uidX);

        // The whole line copies the UID.
        ImGui.SetCursorScreenPos(min);
        if (ImGui.InvisibleButton($"##identity{kind.Letter()}", new Vector2(width, rowH)))
        {
            ImGui.SetClipboardText(uid);
            hub.Activity.Add(Sync.ActivityKind.Info, kind.DisplayName(), $"Copied your UID {uid}.", kind);
        }
        if (ImGui.IsItemHovered())
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            W.Tooltip($"{kind.DisplayName()}: {name}\nUID {uid}\n\nClick to copy your UID.");
        }
    }
}
