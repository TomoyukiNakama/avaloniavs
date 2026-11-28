using System;
using System.Collections.Generic;

namespace AvaloniaVs.Previewer.Protocol
{
    // Message GUIDs and field names mirror Avalonia.Remote.Protocol (see AvaloniaRider's AvaloniaMessages.kt).

    public abstract class AvaloniaMessage { }

    /// <summary>Messages sent from the IDE to the designer host.</summary>
    public abstract class OutgoingMessage : AvaloniaMessage
    {
        internal abstract Guid TypeId { get; }
        internal abstract IEnumerable<KeyValuePair<string, object?>> ToBson();

        protected static KeyValuePair<string, object?> F(string name, object? value) =>
            new KeyValuePair<string, object?>(name, value);
    }

    public enum PixelFormat
    {
        Rgb565 = 0,
        Rgba8888 = 1,
        Bgra8888 = 2,
    }

    public enum InputModifiers
    {
        Alt,
        Control,
        Shift,
        Windows,
        LeftMouseButton,
        RightMouseButton,
        MiddleMouseButton,
    }

    public enum MouseButton
    {
        None,
        Left,
        Right,
        Middle,
    }

    // ---------------- Incoming ----------------

    public sealed class StartDesignerSessionMessage : AvaloniaMessage
    {
        public static readonly Guid Id = new Guid("854887cf-2694-4eb6-b499-7461b6fb96c7");
        public string SessionId { get; set; } = "";
    }

    public sealed class ExceptionDetails
    {
        public string? ExceptionType { get; set; }
        public string? Message { get; set; }
        public int? LineNumber { get; set; }
        public int? LinePosition { get; set; }

        /// <summary>
        /// The error location. Avalonia 12 reports XAML compile errors as an AggregateException without
        /// LineNumber, so fall back to the "Line N, position M" text inside the message.
        /// </summary>
        public (int Line, int Position)? GetLocation()
        {
            if (LineNumber is int line && line > 0) return (line, LinePosition ?? 0);
            var match = System.Text.RegularExpressions.Regex.Match(Message ?? "", @"Line (\d+), position (\d+)");
            if (match.Success) return (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value));
            return null;
        }

        public override string ToString()
        {
            var loc = GetLocation();
            var location = loc != null ? $" (line {loc.Value.Line}, position {loc.Value.Position})" : "";
            return $"{ExceptionType}: {Message}{location}";
        }
    }

    public sealed class UpdateXamlResultMessage : AvaloniaMessage
    {
        public static readonly Guid Id = new Guid("b7a70093-0c5d-47fd-9261-22086d43a2e2");
        public string? Error { get; set; }
        public string? Handle { get; set; }
        public ExceptionDetails? Exception { get; set; }
    }

    public sealed class FrameMessage : AvaloniaMessage
    {
        public static readonly Guid Id = new Guid("F58313EE-FE69-4536-819D-F52EDF201A0E");
        public long SequenceId { get; set; }
        public PixelFormat Format { get; set; }
        public byte[] Data { get; set; } = Array.Empty<byte>();
        public int Width { get; set; }
        public int Height { get; set; }
        public int Stride { get; set; }
        /// <summary>Only sent by newer Avalonia versions; 0 when absent.</summary>
        public double DpiX { get; set; }
        public double DpiY { get; set; }
    }

    public sealed class RequestViewportResizeMessage : AvaloniaMessage
    {
        public static readonly Guid Id = new Guid("9b47b3d8-61df-4c38-acd4-8c1bb72554ac");
        public double Width { get; set; }
        public double Height { get; set; }
    }

    public sealed class HtmlTransportStartedMessage : AvaloniaMessage
    {
        public static readonly Guid Id = new Guid("53778004-78fa-4381-8ec3-176a6f2328b6");
        public string Uri { get; set; } = "";
    }

    // ---------------- Outgoing ----------------

    public sealed class UpdateXamlMessage : OutgoingMessage
    {
        public static readonly Guid Id = new Guid("9aec9a2e-6315-4066-b4ba-e9a9efd0f8cc");
        public string Xaml { get; set; } = "";
        public string AssemblyPath { get; set; } = "";
        public string XamlFileProjectPath { get; set; } = "";

        internal override Guid TypeId => Id;
        internal override IEnumerable<KeyValuePair<string, object?>> ToBson() => new[]
        {
            F(nameof(Xaml), Xaml), F(nameof(AssemblyPath), AssemblyPath), F(nameof(XamlFileProjectPath), XamlFileProjectPath),
        };
    }

    public sealed class ClientSupportedPixelFormatsMessage : OutgoingMessage
    {
        public static readonly Guid Id = new Guid("63481025-7016-43FE-BADC-F2FD0F88609E");
        public PixelFormat[] Formats { get; set; } = Array.Empty<PixelFormat>();

        internal override Guid TypeId => Id;
        internal override IEnumerable<KeyValuePair<string, object?>> ToBson() => new[] { F(nameof(Formats), Formats) };
    }

    public sealed class ClientRenderInfoMessage : OutgoingMessage
    {
        public static readonly Guid Id = new Guid("7A3c25d3-3652-438D-8EF1-86E942CC96C0");
        public double DpiX { get; set; }
        public double DpiY { get; set; }

        internal override Guid TypeId => Id;
        internal override IEnumerable<KeyValuePair<string, object?>> ToBson() => new[] { F(nameof(DpiX), DpiX), F(nameof(DpiY), DpiY) };
    }

    public sealed class ClientViewportAllocatedMessage : OutgoingMessage
    {
        public static readonly Guid Id = new Guid("BD7A8DE6-3DB8-4A13-8583-D6D4AB189A31");
        public double Width { get; set; }
        public double Height { get; set; }
        public double DpiX { get; set; }
        public double DpiY { get; set; }

        internal override Guid TypeId => Id;
        internal override IEnumerable<KeyValuePair<string, object?>> ToBson() => new[]
        {
            F(nameof(Width), Width), F(nameof(Height), Height), F(nameof(DpiX), DpiX), F(nameof(DpiY), DpiY),
        };
    }

    public sealed class FrameReceivedMessage : OutgoingMessage
    {
        public static readonly Guid Id = new Guid("68014F8A-289D-4851-8D34-5367EDA7F827");
        public long SequenceId { get; set; }

        internal override Guid TypeId => Id;
        internal override IEnumerable<KeyValuePair<string, object?>> ToBson() => new[] { F(nameof(SequenceId), SequenceId) };
    }

    public abstract class PointerEventMessageBase : OutgoingMessage
    {
        public InputModifiers[] Modifiers { get; set; } = Array.Empty<InputModifiers>();
        public double X { get; set; }
        public double Y { get; set; }

        protected IEnumerable<KeyValuePair<string, object?>> BaseFields() => new[]
        {
            F(nameof(Modifiers), Modifiers), F(nameof(X), X), F(nameof(Y), Y),
        };
    }

    public sealed class PointerMovedEventMessage : PointerEventMessageBase
    {
        public static readonly Guid Id = new Guid("6228F0B9-99F2-4F62-A621-414DA2881648");
        internal override Guid TypeId => Id;
        internal override IEnumerable<KeyValuePair<string, object?>> ToBson() => BaseFields();
    }

    public sealed class PointerPressedEventMessage : PointerEventMessageBase
    {
        public static readonly Guid Id = new Guid("7E9E2818-F93F-411A-800E-6B1AEB11DA46");
        public MouseButton Button { get; set; }
        internal override Guid TypeId => Id;
        internal override IEnumerable<KeyValuePair<string, object?>> ToBson() =>
            new List<KeyValuePair<string, object?>>(BaseFields()) { F(nameof(Button), Button) };
    }

    public sealed class PointerReleasedEventMessage : PointerEventMessageBase
    {
        public static readonly Guid Id = new Guid("4ADC84EE-E7C8-4BCF-986C-DE3A2F78EDE4");
        public MouseButton Button { get; set; }
        internal override Guid TypeId => Id;
        internal override IEnumerable<KeyValuePair<string, object?>> ToBson() =>
            new List<KeyValuePair<string, object?>>(BaseFields()) { F(nameof(Button), Button) };
    }

    public sealed class ScrollEventMessage : PointerEventMessageBase
    {
        public static readonly Guid Id = new Guid("79301A05-F02D-4B90-BB39-472563B504AE");
        public double DeltaX { get; set; }
        public double DeltaY { get; set; }
        internal override Guid TypeId => Id;
        internal override IEnumerable<KeyValuePair<string, object?>> ToBson() =>
            new List<KeyValuePair<string, object?>>(BaseFields()) { F(nameof(DeltaX), DeltaX), F(nameof(DeltaY), DeltaY) };
    }

    internal static class IncomingMessageDecoder
    {
        /// <summary>Returns null for message types we don't know about (they're skipped, not fatal).</summary>
        public static AvaloniaMessage? Decode(Guid typeId, byte[] body)
        {
            if (typeId == FrameMessage.Id)
            {
                var d = Bson.Read(body);
                return new FrameMessage
                {
                    SequenceId = d.GetInt64("SequenceId"),
                    Format = (PixelFormat)d.GetInt32("Format"),
                    Data = d.GetBytes("Data"),
                    Width = d.GetInt32("Width"),
                    Height = d.GetInt32("Height"),
                    Stride = d.GetInt32("Stride"),
                    DpiX = d.GetDouble("DpiX"),
                    DpiY = d.GetDouble("DpiY"),
                };
            }
            if (typeId == StartDesignerSessionMessage.Id)
                return new StartDesignerSessionMessage { SessionId = Bson.Read(body).GetString("SessionId") ?? "" };
            if (typeId == UpdateXamlResultMessage.Id)
            {
                var d = Bson.Read(body);
                var ex = d.GetDocument("Exception");
                return new UpdateXamlResultMessage
                {
                    Error = d.GetString("Error"),
                    Handle = d.GetString("Handle"),
                    Exception = ex == null ? null : new ExceptionDetails
                    {
                        ExceptionType = ex.GetString("ExceptionType"),
                        Message = ex.GetString("Message"),
                        LineNumber = ex.GetNullableInt32("LineNumber"),
                        LinePosition = ex.GetNullableInt32("LinePosition"),
                    },
                };
            }
            if (typeId == RequestViewportResizeMessage.Id)
            {
                var d = Bson.Read(body);
                return new RequestViewportResizeMessage { Width = d.GetDouble("Width"), Height = d.GetDouble("Height") };
            }
            if (typeId == HtmlTransportStartedMessage.Id)
                return new HtmlTransportStartedMessage { Uri = Bson.Read(body).GetString("Uri") ?? "" };
            return null;
        }
    }
}
