using PlcSimulator.Core.Protocols;
using PlcSimulator.Devices;
using PlcSimulator.Devices.Stations;

namespace PlcSimulator.App.Conveyor;

/// <summary>
/// 输送机模拟 WCS 发单与完成握手清零的协议适配辅助逻辑。
/// 完整兼容 Modbus（NTI / CATL / 自定义协议）、S7 共享/分 DB 以及站台级 S7 ack 握手模式。
/// </summary>
internal static class ConveyorSelfTestHelper
{
    public readonly record struct DispatchRequest(
        DeviceRuntime Device,
        StationRuntime StartStation,
        StationRuntime TargetStation,
        string TaskCode,
        string Barcode,
        long GoodsType,
        bool AutoInjectIfEmpty);

    public readonly record struct DispatchValidation(bool IsValid, string Message)
    {
        public static DispatchValidation Ok => new(true, string.Empty);

        public static DispatchValidation Fail(string message) => new(false, message);
    }

    public static DispatchValidation Validate(DispatchRequest request, ConveyorStationMachine? startMachine)
    {
        if (string.Equals(request.StartStation.StationNo, request.TargetStation.StationNo, StringComparison.Ordinal))
        {
            return DispatchValidation.Fail("起点站台与终点站台不能相同。");
        }

        if (string.Equals(request.StartStation.PrimaryStationNo, request.TargetStation.PrimaryStationNo, StringComparison.Ordinal))
        {
            return DispatchValidation.Fail("起点与终点属于同一物理站台，无法执行跨站搬运。");
        }

        if (string.IsNullOrWhiteSpace(request.TaskCode) || request.TaskCode.Trim() == "0")
        {
            return DispatchValidation.Fail("任务号不能为空，且不能为 0。");
        }

        if (startMachine is null)
        {
            return DispatchValidation.Fail($"未找到起点站台 {request.StartStation.StationNo} 的状态机实例。");
        }

        StationSnapshot snap = startMachine.Snapshot();
        if (snap.Manual)
        {
            return DispatchValidation.Fail($"起点站台 {request.StartStation.StationNo} 当前处于手动模式，请先恢复自动。");
        }

        if (snap.State == StationState.Fault)
        {
            return DispatchValidation.Fail($"起点站台 {request.StartStation.StationNo} 当前处于故障状态，请先复位。");
        }

        if (snap.IsBusy)
        {
            return DispatchValidation.Fail($"起点站台 {request.StartStation.StationNo} 当前正在作业（{snap.StateText}），请等待完成或清空后再发单。");
        }

        ConveyorSemanticsConfig sem = request.Device.ProtocolDefinition.ConveyorSemantics ?? new ConveyorSemanticsConfig();

        if (!ValidateFieldFormat(request.Device, sem.TaskNumField, request.TaskCode.Trim(), "任务号", out string taskError))
        {
            return DispatchValidation.Fail(taskError);
        }

        if (!ValidateFieldFormat(request.Device, sem.ToField, request.TargetStation.StationNo, "目标站台", out string toError))
        {
            return DispatchValidation.Fail(toError);
        }

        if (!ValidateFieldFormat(request.Device, sem.FromField, request.StartStation.StationNo, "起始站台", out string fromError))
        {
            return DispatchValidation.Fail(fromError);
        }

        if (request.GoodsType < 0)
        {
            return DispatchValidation.Fail("货物类型不能为负数。");
        }

        return DispatchValidation.Ok;
    }

    /// <summary>
    /// 在仿真引擎线程上执行模拟 WCS 写入指令区动作：
    /// 如需先上货则复用 <see cref="ConveyorStationMachine.InjectCargo"/>，随后按协议布局写入指令区各字段。
    /// </summary>
    public static bool WriteCommandOnEngineThread(
        DispatchRequest request,
        ConveyorStationMachine startMachine,
        out string error)
    {
        error = string.Empty;
        StationRuntime station = startMachine.Station;
        DeviceRuntime device = station.Device;
        ConveyorSemanticsConfig sem = device.ProtocolDefinition.ConveyorSemantics ?? new ConveyorSemanticsConfig();

        if (startMachine.IsManual)
        {
            error = $"起点站台 {station.StationNo} 已切换为手动，已取消本次发单。";
            return false;
        }

        if (startMachine.State == StationState.Fault || startMachine.IsBusy)
        {
            error = $"起点站台 {station.StationNo} 当前状态为 {startMachine.Snapshot().StateText}，无法下发新任务。";
            return false;
        }

        string cleanTask = request.TaskCode.Trim();
        string cleanBarcode = request.Barcode.Trim();
        string fromNo = request.StartStation.StationNo;
        string toNo = request.TargetStation.StationNo;

        // 1. 如勾选自动上货且当前无货，先通过已有上货能力置为有货并写入条码/货型（任务号留空，交由后续指令区写入触发）。
        if (request.AutoInjectIfEmpty && startMachine.State == StationState.Idle)
        {
            startMachine.InjectCargo(cleanBarcode, request.GoodsType, taskCode: string.Empty, toStationNo: string.Empty);
        }
        else if (cleanBarcode.Length > 0 && !string.IsNullOrWhiteSpace(sem.BarcodeField))
        {
            // 状态机 FinishAction 从上报区读取随货条码，同步写入确保带条码搬运一致。
            station.TryWriteOutgoingText(sem.BarcodeField, cleanBarcode);
        }

        // 2. 先写辅助字段（from / to / goodstype / barcode），最后写 tasknum 及站台级 S7 触发字，确保状态机读取完整参数。
        if (!TryWriteIncomingField(station, sem.FromField, fromNo, out error))
        {
            return false;
        }

        if (!TryWriteIncomingField(station, sem.ToField, toNo, out error))
        {
            return false;
        }

        if (!TryWriteIncomingInt64(station, sem.GoodsTypeField, Math.Max(0, request.GoodsType), out error))
        {
            return false;
        }

        if (cleanBarcode.Length > 0)
        {
            TryWriteIncomingField(station, sem.BarcodeField, cleanBarcode, out _);
        }

        // 清理上一次残留的握手清零值，避免刚进入 Done 时被旧清零值误触发。
        string? handshakeField = StationInitializer.ResolveHandshakeFieldName(device.ProtocolDefinition);
        if (!string.IsNullOrWhiteSpace(handshakeField) && !UsesStationS7AckHandshake(station, handshakeField))
        {
            int setVal = ResolveHandshakeSetValue(station, sem);
            int clearVal = ResolveHandshakeClearValue(station, sem);
            if (!ReferenceEquals(device.WriteSpace, device.Space))
            {
                if (clearVal != 0)
                {
                    station.ClearFieldInArea("write", handshakeField);
                }
                else if (setVal != 0)
                {
                    station.TryWriteInt64("write", handshakeField, setVal, allowFallback: true);
                }
            }
            else if (clearVal != 0
                && station.TryReadInt64("write", handshakeField, out long curHandshake, allowFallback: true)
                && curHandshake == clearVal)
            {
                station.ClearFieldInArea("write", handshakeField);
            }
        }

        if (!TryWriteIncomingField(station, sem.TaskNumField, cleanTask, out error))
        {
            return false;
        }

        // 3. 站台级 S7 模式（station.Config.S7 且 device.Config.S7Conveyor == null）：
        //    ack 模式需要置位指令触发字（offset +2 = 1），并投影写字段至上报区以便点位监视同步可见。
        if (station.Config.S7 is { } stationS7 && device.Config.S7Conveyor is null)
        {
            if (UsesStationS7AckHandshake(station, handshakeField))
            {
                WriteStationS7Command(station, 1);
            }

            station.PublishIncomingFields(0, stationS7.WriteLength);
        }

        return true;
    }

    /// <summary>
    /// 在仿真引擎线程上模拟 WCS 应答完成握手清零：
    /// 写入协议定义的握手清零值（NTI=2、CATL=0、站台级 S7 ack 写命令字 0），由状态机下个 tick 自动复位。
    /// </summary>
    public static bool AcknowledgeHandshakeClearOnEngineThread(ConveyorStationMachine machine)
    {
        if (machine.State != StationState.Done)
        {
            return false;
        }

        StationRuntime station = machine.Station;
        DeviceRuntime device = station.Device;
        ConveyorSemanticsConfig sem = device.ProtocolDefinition.ConveyorSemantics ?? new ConveyorSemanticsConfig();
        string? handshakeField = StationInitializer.ResolveHandshakeFieldName(device.ProtocolDefinition);

        if (UsesStationS7AckHandshake(station, handshakeField))
        {
            WriteStationS7Command(station, 0);
            return true;
        }

        if (string.IsNullOrWhiteSpace(handshakeField))
        {
            return false;
        }

        int clearValue = ResolveHandshakeClearValue(station, sem);
        return station.TryWriteInt64("write", handshakeField, clearValue, allowFallback: true)
            || station.TryWriteOutgoingInt64(handshakeField, clearValue);
    }

    /// <summary>在引擎线程上清理终点站台写区可能残留的指令字段（仅作用于独立写区或只清非活跃任务，不删除货物）。</summary>
    public static string DescribeHandshakeClearRule(DeviceRuntime device, StationRuntime? station = null)
    {
        ConveyorSemanticsConfig sem = device.ProtocolDefinition.ConveyorSemantics ?? new ConveyorSemanticsConfig();
        string? handshakeField = StationInitializer.ResolveHandshakeFieldName(device.ProtocolDefinition);
        if (station is not null && UsesStationS7AckHandshake(station, handshakeField))
        {
            return "S7 指令字清零（0）";
        }

        if (string.IsNullOrWhiteSpace(handshakeField))
        {
            return "当前协议无握手字段（送达后自动复位）";
        }

        int setVal = station is not null ? ResolveHandshakeSetValue(station, sem) : sem.DefaultSetValue;
        int clearVal = station is not null ? ResolveHandshakeClearValue(station, sem) : sem.DefaultClearValue;
        return $"{handshakeField}: 置 {setVal} → 应答清零 {clearVal}";
    }

    private static bool UsesStationS7AckHandshake(StationRuntime station, string? handshakeField)
        => station.Config.S7 is not null
            && station.Device.Config.S7Conveyor is null
            && string.Equals(handshakeField, "ack", StringComparison.OrdinalIgnoreCase);

    private static int ResolveHandshakeSetValue(StationRuntime station, ConveyorSemanticsConfig sem)
        => station.Simulation.Heartbeat.HasExplicitSetValue
            ? station.Simulation.Heartbeat.SetValue
            : sem.DefaultSetValue;

    private static int ResolveHandshakeClearValue(StationRuntime station, ConveyorSemanticsConfig sem)
        => station.Simulation.Heartbeat.HasExplicitClearValue
            ? station.Simulation.Heartbeat.ClearOnValue
            : sem.DefaultClearValue;

    private static void WriteStationS7Command(StationRuntime station, ushort value)
    {
        Span<byte> bytes = [(byte)(value >> 8), (byte)(value & 0xFF)];
        station.Device.WriteSpace.TryWriteBytes(station.WriteByteOffset + 2, bytes);
    }

    private static bool ValidateFieldFormat(
        DeviceRuntime device,
        string? fieldName,
        string text,
        string displayName,
        out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            return true;
        }

        if (!device.ProtocolDefinition.TryGetFieldWithFallback("write", fieldName, out ProtocolFieldConfig field, out _))
        {
            return true;
        }

        int len = Math.Max(1, field.MaxEndByteOffset);
        byte[] dummy = new byte[len];
        if (!FieldCodec.TryWriteText(dummy, field, device.IncomingPolicy, text, out string codecError))
        {
            error = $"{displayName}格式不符合当前协议（{device.ProtocolDefinition.Name}）：{codecError}";
            return false;
        }

        return true;
    }

    private static bool TryWriteIncomingField(
        StationRuntime station,
        string? fieldName,
        string text,
        out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            return true;
        }

        if (!station.Device.ProtocolDefinition.TryGetFieldWithFallback("write", fieldName, out ProtocolFieldConfig field, out _))
        {
            return true;
        }

        if (field.IsViewOnly)
        {
            return true;
        }

        if (!station.TryWriteFieldText("write", field, text, out error))
        {
            error = $"写入指令字段 {field.Name} 失败：{error}";
            return false;
        }

        return true;
    }

    private static bool TryWriteIncomingInt64(
        StationRuntime station,
        string? fieldName,
        long value,
        out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            return true;
        }

        if (!station.Device.ProtocolDefinition.TryGetFieldWithFallback("write", fieldName, out ProtocolFieldConfig field, out _))
        {
            return true;
        }

        if (field.IsViewOnly)
        {
            return true;
        }

        if (!station.TryWriteInt64("write", fieldName, value, allowFallback: true))
        {
            error = $"写入数值字段 {field.Name} 失败。";
            return false;
        }

        return true;
    }
}
