using Godot;
using HarmonyLib;
using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Game.PeerInput;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2RelayOptimizer;

internal struct RelayPeerInputRefreshMessage : INetMessage
{
    public uint requestId;

    public bool ShouldBroadcast => true;

    public NetTransferMode Mode => NetTransferMode.Reliable;

    public LogLevel LogLevel => LogLevel.Debug;

    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteUInt(requestId);
    }

    public void Deserialize(PacketReader reader)
    {
        requestId = reader.ReadUInt();
    }
}

internal struct RelayPeerInputSnapshotMessage : INetMessage
{
    public bool mouseDown;
    public bool isTargeting;
    public bool hasMousePosition;
    public Vector2 mousePosition;
    public NetScreenType screenType;
    public HoveredModelData hoveredModelData;
    public bool isUsingController;
    public bool hasControllerFocusPosition;
    public Vector2 controllerFocusPosition;

    public bool ShouldBroadcast => true;

    public NetTransferMode Mode => NetTransferMode.Reliable;

    public LogLevel LogLevel => LogLevel.Debug;

    public bool ShouldBuffer => false;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteBool(mouseDown);
        writer.WriteBool(isTargeting);
        writer.WriteBool(hasMousePosition);
        if (hasMousePosition)
        {
            writer.WriteVector2(mousePosition);
        }
        writer.WriteEnum(screenType);
        writer.Write(hoveredModelData);
        writer.WriteBool(isUsingController);
        writer.WriteBool(hasControllerFocusPosition);
        if (hasControllerFocusPosition)
        {
            writer.WriteVector2(controllerFocusPosition);
        }
    }

    public void Deserialize(PacketReader reader)
    {
        mouseDown = reader.ReadBool();
        isTargeting = reader.ReadBool();
        hasMousePosition = reader.ReadBool();
        if (hasMousePosition)
        {
            mousePosition = reader.ReadVector2();
        }
        screenType = reader.ReadEnum<NetScreenType>();
        hoveredModelData = reader.Read<HoveredModelData>();
        isUsingController = reader.ReadBool();
        hasControllerFocusPosition = reader.ReadBool();
        if (hasControllerFocusPosition)
        {
            controllerFocusPosition = reader.ReadVector2();
        }
    }
}

internal static class RelayPeerInputResync
{
    private static readonly ConditionalWeakTable<INetGameService, object>
        AttachedServices = new();

    private static readonly System.Reflection.MethodInfo? SyncScreenMethod =
        AccessTools.Method(typeof(ScreenStateTracker), "SyncLocalScreen");

    private static readonly System.Reflection.FieldInfo? InputStatesField =
        AccessTools.Field(typeof(PeerInputSynchronizer), "_inputStates");

    private static readonly System.Reflection.MethodInfo? HandlePeerInputMethod =
        AccessTools.Method(
            typeof(PeerInputSynchronizer),
            "HandlePeerInputMessage");

    public static void Attach()
    {
        INetGameService netService = RunManager.Instance.NetService;
        if (AttachedServices.TryAdd(netService, new object()))
        {
            netService.RegisterMessageHandler<RelayPeerInputRefreshMessage>(
                OnRefreshRequested);
            netService.RegisterMessageHandler<RelayPeerInputSnapshotMessage>(
                OnSnapshotReceived);
        }
    }

    public static void Detach(INetGameService netService)
    {
        if (AttachedServices.Remove(netService))
        {
            netService.UnregisterMessageHandler<RelayPeerInputRefreshMessage>(
                OnRefreshRequested);
            netService.UnregisterMessageHandler<RelayPeerInputSnapshotMessage>(
                OnSnapshotReceived);
        }
    }

    public static void RequestFullRefresh()
    {
        ForcePublishLocalState();
        if (RunManager.Instance.NetService.IsConnected)
        {
            RunManager.Instance.NetService.SendMessage(
                new RelayPeerInputRefreshMessage
                {
                    requestId = (uint)Random.Shared.NextInt64(1, uint.MaxValue)
                });
        }
    }

    public static void ForcePublishLocalState()
    {
        RunManager? runManager = RunManager.Instance;
        NGame? game = NGame.Instance;
        if (runManager == null ||
            game == null ||
            !GodotObject.IsInstanceValid(game) ||
            !runManager.NetService.IsConnected)
        {
            return;
        }

        PeerInputSynchronizer input = runManager.InputSynchronizer;
        NControllerManager? controller = NControllerManager.Instance;
        bool usingController =
            controller?.IsUsingDirectionalNavigation == true;
        input.SyncLocalIsUsingController(usingController);
        input.SyncLocalMouseDown(
            Input.IsMouseButtonPressed(MouseButton.Left));
        input.SyncLocalIsTargeting(false);
        input.SyncLocalHoveredModel(
            runManager.HoveredModelTracker.GetHoveredModel(
                runManager.NetService.NetId));

        if (usingController &&
            game.GetViewport().GuiGetFocusOwner() is { } focused)
        {
            input.SyncLocalControllerFocus(
                focused.GlobalPosition + focused.Size * 0.5f,
                game);
        }
        else
        {
            input.SyncLocalMousePos(
                game.GetViewport().GetMousePosition(),
                game);
        }

        try
        {
            ScreenStateTracker? tracker = NRun.Instance?.ScreenStateTracker;
            if (tracker != null)
            {
                SyncScreenMethod?.Invoke(tracker, Array.Empty<object>());
            }
        }
        catch (Exception error)
        {
            RelayLog.Warn($"同步本地界面状态失败：{error.Message}");
        }
        PublishReliableSnapshot(input, runManager.NetService.NetId);
    }

    private static void OnRefreshRequested(
        RelayPeerInputRefreshMessage message,
        ulong senderId)
    {
        ForcePublishLocalState();
    }

    private static void OnSnapshotReceived(
        RelayPeerInputSnapshotMessage message,
        ulong senderId)
    {
        PeerInputSynchronizer input = RunManager.Instance.InputSynchronizer;
        PeerInputMessage gameMessage = new()
        {
            mouseDown = message.mouseDown,
            isTargeting = message.isTargeting,
            netMousePos = message.hasMousePosition
                ? message.mousePosition
                : null,
            screenType = message.screenType,
            hoveredModelData = message.hoveredModelData,
            isUsingController = message.isUsingController,
            controllerFocusPosition = message.hasControllerFocusPosition
                ? message.controllerFocusPosition
                : null
        };
        try
        {
            HandlePeerInputMethod?.Invoke(
                input,
                new object[] { gameMessage, senderId });
        }
        catch (Exception error)
        {
            RelayLog.Warn($"应用远端输入快照失败：{error.Message}");
        }
    }

    private static void PublishReliableSnapshot(
        PeerInputSynchronizer input,
        ulong localPlayerId)
    {
        if (InputStatesField?.GetValue(input)
            is not System.Collections.IEnumerable states)
        {
            return;
        }
        object? local = null;
        foreach (object state in states)
        {
            if (state.GetType().GetField("playerId")?.GetValue(state)
                is ulong playerId &&
                playerId == localPlayerId)
            {
                local = state;
                break;
            }
        }
        if (local == null)
        {
            return;
        }

        Vector2 mouse = ReadField<Vector2>(local, "netMousePosition");
        Vector2 focus = ReadField<Vector2>(
            local,
            "controllerFocusPosition");
        RelayPeerInputSnapshotMessage message = new()
        {
            mouseDown = ReadField<bool>(local, "isMouseDown"),
            isTargeting = ReadField<bool>(local, "isTargeting"),
            hasMousePosition = mouse != Vector2.Zero,
            mousePosition = mouse,
            screenType = ReadField<NetScreenType>(local, "netScreenType"),
            hoveredModelData = ReadField<HoveredModelData>(
                local,
                "hoveredModelData"),
            isUsingController = ReadField<bool>(local, "isUsingController"),
            hasControllerFocusPosition = focus != Vector2.Zero,
            controllerFocusPosition = focus
        };
        RunManager.Instance.NetService.SendMessage(message);
    }

    private static T ReadField<T>(object target, string fieldName)
    {
        object? value = target.GetType().GetField(fieldName)?.GetValue(target);
        return value is T result ? result : default!;
    }
}
