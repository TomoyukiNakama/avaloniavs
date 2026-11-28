using System.Collections.Generic;

namespace AvaloniaVs.LanguageService
{
    public enum CompletionKind
    {
        Class,
        Property,
        AttachedProperty,
        Event,
        EnumValue,
        Namespace,
        MarkupExtension,
        Resource,
        Method,
        Keyword,
        Color,
        Name,
        Snippet,
    }

    /// <summary>A replacement of <see cref="Length"/> characters at <see cref="Offset"/> (document offsets before any edit).</summary>
    public sealed class TextEdit
    {
        public int Offset { get; set; }
        public int Length { get; set; }
        public string Text { get; set; } = "";
    }

    /// <summary>A method to add to the code-behind class when an event handler completion is committed.</summary>
    public sealed class NewEventHandler
    {
        /// <summary>Full name of the code-behind class (x:Class).</summary>
        public string ClassName { get; set; } = "";
        public string MethodName { get; set; } = "";
        public string ArgsTypeName { get; set; } = "System.EventArgs";
    }

    public sealed class CompletionItem
    {
        public string DisplayText { get; set; } = "";
        public string InsertText { get; set; } = "";
        public CompletionKind Kind { get; set; }

        /// <summary>Short text shown next to the item (a type or namespace).</summary>
        public string? Detail { get; set; }

        /// <summary>Signature shown in the description tooltip.</summary>
        public string? Description { get; set; }

        /// <summary>XML documentation member id ("T:Ns.Type", "P:Ns.Type.Prop"), see <see cref="DocumentationProvider"/>.</summary>
        public string? DocumentationId { get; set; }

        /// <summary>Where to put the caret after inserting: this many characters before the end of the inserted text.</summary>
        public int CaretBackOffset { get; set; }

        /// <summary>Ask for completions again after inserting (e.g. after <c>Name=""</c>).</summary>
        public bool Retrigger { get; set; }

        /// <summary>Further edits elsewhere in the document (e.g. a missing xmlns declaration).</summary>
        public List<TextEdit> AdditionalEdits { get; } = new List<TextEdit>();

        public NewEventHandler? NewHandler { get; set; }

        /// <summary>Lower sorts first among items that match equally well.</summary>
        public int Priority { get; set; } = 5;
    }

    public sealed class CompletionResult
    {
        /// <summary>The text range a committed item replaces.</summary>
        public int ReplaceStart { get; set; }
        public int ReplaceLength { get; set; }
        public List<CompletionItem> Items { get; } = new List<CompletionItem>();
    }

    public sealed class QuickInfo
    {
        public int Start { get; set; }
        public int Length { get; set; }

        /// <summary>One-line signature, e.g. "class Avalonia.Controls.Button".</summary>
        public string Signature { get; set; } = "";
        public string? DocumentationId { get; set; }

        /// <summary>Extra lines (e.g. the x:DataType in scope).</summary>
        public List<string> Notes { get; } = new List<string>();

        /// <summary>A picture of the value (Grid cell, Thickness, path data, image) for the editor to draw.</summary>
        public ValueVisual? Visual { get; set; }
    }

    public enum DefinitionKind
    {
        /// <summary>A type; <see cref="DefinitionTarget.TypeName"/> is set.</summary>
        Type,
        /// <summary>A property, event or method of <see cref="DefinitionTarget.TypeName"/>.</summary>
        Member,
        /// <summary>A position in the same document (x:Name, x:Key).</summary>
        Document,
    }

    public sealed class DefinitionTarget
    {
        public DefinitionKind Kind { get; set; }
        public string? TypeName { get; set; }
        public string? MemberName { get; set; }
        public string? AssemblyName { get; set; }
        public int DocumentOffset { get; set; }

        /// <summary>The range of the symbol the request was made on.</summary>
        public int Start { get; set; }
        public int Length { get; set; }
    }
}
