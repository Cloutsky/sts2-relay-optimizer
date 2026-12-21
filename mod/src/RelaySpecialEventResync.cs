using System.Runtime.CompilerServices;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Ancients;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using Page = Sts2RelayOptimizer.RelayEventPageResync.PlayerPage;

namespace Sts2RelayOptimizer;

internal static class RelaySpecialEventResync
{
    internal const string Capability = "sts2_relay_optimizer_special_dialogue-1";
    internal sealed record SpecialState(string? DialogueKey, int Line, int Score, string?[] Relics);
    private sealed record RestoredVisuals;
    private sealed record LocalDialogue(string Room, string Key, int Line);
    private static readonly ConditionalWeakTable<EventModel, RestoredVisuals> Restoring = new();
    private static readonly ConditionalWeakTable<NAncientEventLayout, LocalDialogue> PendingLine = new();
    private const string ArchitectDescription = "PROCEED.description";

    internal static bool Supports(Type type) => type == typeof(TheArchitect) ||
        type.Assembly == typeof(AncientEventModel).Assembly && typeof(AncientEventModel).IsAssignableFrom(type);

    internal static SpecialState Capture(EventModel model)
    {
        if (model is TheArchitect)
        {
            AncientDialogue? dialogue = Get<AncientDialogue?>(model, "_dialogue");
            return new SpecialState(dialogue?.Lines.FirstOrDefault()?.LineText?.LocEntryKey,
                Get<int>(model, "_currentLineIndex"), Get<int>(model, "_score"), []);
        }
        return new SpecialState(null, 0, 0, model.CurrentOptions.Select(option =>
        {
            if (option.Relic is not { } relic)
            {
                return null;
            }
            PacketWriter writer = new();
            writer.Write(relic.ToSerializable());
            return Convert.ToBase64String(writer.Buffer, 0, writer.BytePosition);
        }).ToArray());
    }

    internal static bool CanRestore(Type type, Page page)
    {
        if (page.Data.Special is not { } saved || saved.Relics == null)
        {
            return false;
        }
        if (type == typeof(TheArchitect))
        {
            return !page.Finished && page.Description == ArchitectDescription && saved.Line >= 0 &&
                saved.Relics.Length == 0 && page.Options is [var key] &&
                (key == "PROCEED" || key == $"THE_ARCHITECT.dialogue.{saved.Line}" && saved.DialogueKey != null);
        }
        if (saved.Relics.Length != page.Options.Length)
        {
            return false;
        }
        return page.Finished ? page.Options.Length == 0 : page.Options.Length > 0 &&
            page.Options.Select((key, i) => saved.Relics[i] != null || key == "PROCEED" ||
                type == typeof(Neow) || type == typeof(Orobas) && key == "OROBAS.pages.INITIAL.options.OPTION_POOL_3_LOCKED").All(valid => valid);
    }

    internal static IReadOnlyList<EventOption> RestoreOptions(EventModel model, Page page)
    {
        Restoring.GetOrCreateValue(model);
        SpecialState saved = page.Data.Special!;
        if (model is TheArchitect architect)
        {
            AncientDialogue? dialogue = saved.DialogueKey == null ? null : FindDialogue(architect.DialogueSet, saved.DialogueKey)
                ?? throw new InvalidDataException("终局台词与当前游戏版本不一致。");
            if (dialogue != null && saved.Line >= dialogue.Lines.Count)
            {
                throw new InvalidDataException("终局对白进度超出范围。");
            }
            Set(architect, "_dialogue", dialogue);
            Set(architect, "_currentLineIndex", saved.Line);
            Set(architect, "_score", saved.Score);
            string factory = dialogue == null ? "CreateProceedOption" : "CreateOptionForCurrentLine";
            return [(EventOption)AccessTools.Method(typeof(TheArchitect), factory).Invoke(architect, null)!];
        }
        if (page.Finished)
        {
            return [];
        }
        var ancient = (AncientEventModel)model;
        if (ancient is Neow && page.Options.Length == 1 && saved.Relics[0] == null && page.Options[0] != "PROCEED")
        {
            if (page.Options[0] == "BLITZ")
            {
                return [new EventOption(ancient, RelayEventCombatResync.BindOption(ancient, "OnBlitzOptionSelected"),
                    new LocString("ascension", "BLITZ.NEOW.title"), new LocString("ascension", "BLITZ.NEOW.description"), "BLITZ", [])];
            }
            if (ancient.Owner!.RunState.Modifiers.Any(modifier => modifier.GetType().Assembly != typeof(Neow).Assembly))
            {
                throw new InvalidDataException("自定义模组的涅奥选项无法恢复。");
            }
            // Build the native modifier callbacks without running any of them.
            AccessTools.Method(typeof(Neow), "GenerateNeowModifiers").Invoke(ancient, null);
            return [Get<List<EventOption>>(ancient, "_modifierOptions").Single(option => option.TextKey == page.Options[0])];
        }

        List<EventOption> options = new(page.Options.Length);
        for (int i = 0; i < page.Options.Length; i++)
        {
            string key = page.Options[i];
            if (saved.Relics[i] is { } payload)
            {
                PacketReader reader = new();
                reader.Reset(Convert.FromBase64String(payload));
                RelicModel relic = RelicModel.FromSerializable(reader.Read<SerializableRelic>());
                string[] parts = key.Split('.');
                if (parts is not [_, "pages", var pageName, "options", var id] || id != relic.Id.Entry)
                {
                    throw new InvalidDataException("远古遗物与已保存的选项不一致。");
                }
                var option = (EventOption)AccessTools.Method(typeof(AncientEventModel), "RelicOption", [typeof(RelicModel), typeof(string)])
                    .Invoke(ancient, [relic, pageName])!;
                if (relic.Id.Entry == "SERE_TALON")
                {
                    option.ThatDecreasesMaxHp(9m);
                }
                options.Add(option);
            }
            else
            {
                options.Add(key == "PROCEED" ? new EventOption(ancient, NEventRoom.Proceed, key, false, true)
                    : new EventOption(ancient, null, key));
            }
        }
        AccessTools.Field(typeof(AncientEventModel), "_generatedOptions").SetValue(ancient, options);
        return options;
    }

    internal static int SelectLine(int recorded, int count) => Math.Clamp(recorded, 0, Math.Max(0, count - 1));

    private static AncientDialogue? FindDialogue(AncientDialogueSet set, string key) =>
        set.GetAllDialogues().SingleOrDefault(dialogue => dialogue.Lines.FirstOrDefault()?.LineText?.LocEntryKey == key);

    private static string LocalRoomKey(AncientEventModel eventModel)
    {
        var owner = eventModel.Owner!;
        var location = owner.RunState.MapLocation;
        return FormattableString.Invariant(
            $"{Get<long>(RunManager.Instance, "_startTime")}|{owner.NetId}|{location.actIndex}:{location.coord?.col}:{location.coord?.row}|{eventModel.Id.Entry}");
    }

    private static string LocalPath => Path.Combine(OS.GetUserDataDir(), "sts2_relay_optimizer",
        $"ancient-dialogue-{SaveManager.Instance.CurrentProfileId}.json");

    [HarmonyPatch(typeof(NAncientEventLayout), nameof(NAncientEventLayout.SetDialogue))]
    private static class RestoreLinesPatch
    {
        private static void Prefix(NAncientEventLayout __instance, AncientEventModel ____ancientEvent,
            ref IReadOnlyList<AncientDialogueLine> lines)
        {
            if (!Restoring.Remove(____ancientEvent))
            {
                return;
            }
            if (____ancientEvent.IsFinished)
            {
                lines = [];
                return;
            }
            try
            {
                if (!File.Exists(LocalPath) ||
                    JsonSerializer.Deserialize<LocalDialogue>(File.ReadAllText(LocalPath)) is not { } checkpoint ||
                    checkpoint.Room != LocalRoomKey(____ancientEvent) ||
                    FindDialogue(____ancientEvent.DialogueSet, checkpoint.Key) is not { } dialogue)
                {
                    return;
                }
                lines = dialogue.Lines;
                foreach (AncientDialogueLine line in lines)
                {
                    line.LineText?.Add("Act1Name", ____ancientEvent.Owner!.RunState.Acts[0].Title);
                }
                PendingLine.Add(__instance, checkpoint);
            }
            catch (Exception error)
            {
                RelayLog.Warn($"无法读取远古对白进度：{error.Message}");
            }
        }
    }

    [HarmonyPatch(typeof(NAncientEventLayout), "SetDialogueLineAndAnimate")]
    private static class RememberLinePatch
    {
        private static void Prefix(NAncientEventLayout __instance, List<AncientDialogueLine> ____dialogue, ref int lineIndex)
        {
            if (PendingLine.TryGetValue(__instance, out LocalDialogue? checkpoint))
            {
                PendingLine.Remove(__instance);
                lineIndex = SelectLine(checkpoint.Line, ____dialogue.Count);
            }
        }

        private static void Postfix(AncientEventModel ____ancientEvent, List<AncientDialogueLine> ____dialogue, int lineIndex)
        {
            if (____dialogue.FirstOrDefault()?.LineText?.LocEntryKey is not { } key)
            {
                return;
            }
            try
            {
                string path = LocalPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new LocalDialogue(LocalRoomKey(____ancientEvent), key, lineIndex)));
                File.Move(path + ".tmp", path, overwrite: true);
            }
            catch (Exception error)
            {
                RelayLog.Warn($"无法保存远古对白进度：{error.Message}");
            }
        }
    }

    [HarmonyPatch(typeof(TheArchitect), nameof(TheArchitect.OnRoomEnter))]
    private static class RestoreArchitectVisualsPatch
    {
        private static bool Prefix(TheArchitect __instance)
        {
            if (!Restoring.Remove(__instance))
            {
                return true;
            }
            var creature = NCombatRoom.Instance?.CreatureNodes.FirstOrDefault(node => node.Entity.IsEnemy)?.Entity;
            Set(__instance, "_architectCreature", creature);
            if (Get<AncientDialogue?>(__instance, "_dialogue") is { } dialogue)
            {
                AncientDialogueLine line = dialogue.Lines[Get<int>(__instance, "_currentLineIndex")];
                if (AccessTools.Method(typeof(TheArchitect), "GetSpeaker").Invoke(__instance, [line.Speaker]) is { } speaker)
                {
                    AccessTools.Method(typeof(TheArchitect), "ShowSpeechBubble").Invoke(__instance, [line, speaker]);
                }
            }
            return false;
        }
    }

    private static T Get<T>(object model, string field) => (T)AccessTools.Field(model.GetType(), field).GetValue(model)!;
    private static void Set(object model, string field, object? value) => AccessTools.Field(model.GetType(), field).SetValue(model, value);
}
