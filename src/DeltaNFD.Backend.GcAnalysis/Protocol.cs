#nullable enable
using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeltaNFD.GcIpc;

internal sealed record Query(string Command, string? Path = null, int Index = 0, int Tab = 0,
    int Page = 0, int Series = 0, bool Combat = false, bool Periodic = false,
    int Scenario = 0, string Extra = "", string Metric = "");

internal sealed record Card(string ShortTitle, string PlainDetail, string Severity,
    string? CategoryTag = null, string? ActionTarget = null, string? CopyText = null);
internal sealed record Sample(string Time, double Value);
internal sealed record Overview(string Fps, string FpsHint, string Gc, string GcHint, string Jank,
    string JankHint, string Hardware, bool HasGame, bool UsePeriodic, Card[] Findings, Card[] Items, Card[] Healthy);
internal sealed class Reply
{
    public string? Error { get; set; }
    public string? Path { get; set; }
    public string? Status { get; set; }
    public string[] Sessions { get; set; } = [];
    public string[] Scenarios { get; set; } = [];
    public string Hud { get; set; } = "";
    public Overview? Summary { get; set; }
    public Sample[] Points { get; set; } = [];
    public string Metrics { get; set; } = "";
    public string Help { get; set; } = "";
    public string Text { get; set; } = "";
    public string[] Headers { get; set; } = [];
    public string[][] Rows { get; set; } = [];
    public int Total { get; set; }
    public int Page { get; set; }
}

// Private redirected streams, one request at a time. Both endpoints bound allocations before reading.
[JsonSerializable(typeof(Query))]
[JsonSerializable(typeof(Reply))]
internal partial class GcJson : JsonSerializerContext
{
    internal const int PageSize = 10, MaxRequest = 1024 * 1024, MaxReply = 64 * 1024 * 1024;
    internal static byte[] Read(BinaryReader input, int limit)
    {
        var size = input.ReadInt32();
        if (size <= 0 || size > limit) throw new InvalidDataException("卡顿分析消息长度无效。");
        byte[] data = input.ReadBytes(size);
        if (data.Length != size) throw new EndOfStreamException("卡顿分析后端已断开。");
        return data;
    }
    internal static void Send(BinaryWriter output, byte[] data, int limit)
    {
        if (data.Length > limit) throw new InvalidDataException("卡顿分析数据过大，请缩小范围。");
        output.Write(data.Length);
        output.Write(data);
        output.Flush();
    }
}
