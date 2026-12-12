using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;

namespace ScreenOCRTranslator.NumericPrototype;

internal enum InkUse
{
    ReplaceableText,
    ConfirmedNumber,
    Uncertain,
    Graphic
}

// A capture number is local to one monitoring session and one source window.
internal readonly record struct FrameIdentity(nint Window, long Session, long Capture, Size SourceSize,
    Rectangle SourceCrop, bool IsReplay)
{
    internal bool IsValid => (IsReplay || Window != 0) && Session > 0 && Capture > 0 &&
        SourceSize.Width > 0 && SourceSize.Height > 0 && SourceCrop.Width > 0 && SourceCrop.Height > 0 &&
        new Rectangle(Point.Empty, SourceSize).Contains(SourceCrop);
}

internal sealed record FrameInk(Rectangle Bounds, InkUse Use, string Value = null,
    float? Confidence = null, Rectangle[] InkRuns = null);

// A rectangle from Zoo, the reply, or the cache is a request. This separate
// proof is issued only from independently reviewed literal ink on a replay.
// A live producer needs its own evidence before it can issue a proof.
internal sealed class ReviewedLiteral
{
    private readonly int[] reviewedPixels;
    internal FrameIdentity Frame { get; }
    internal Rectangle Bounds { get; }

    private ReviewedLiteral(FrameIdentity frame, Rectangle bounds, int[] pixels)
    {
        Frame = frame;
        Bounds = bounds;
        reviewedPixels = pixels;
    }

    internal static ReviewedLiteral FromReplay(FrameIdentity frame, Bitmap reference, Rectangle cell,
        Color reviewedBackground, IReadOnlyList<Rectangle> literalInk)
    {
        if (!frame.IsReplay || !frame.IsValid || reference == null || reference.Size != frame.SourceSize ||
            cell.Width <= 0 || cell.Height <= 0 || !frame.SourceCrop.Contains(cell) ||
            literalInk == null || literalInk.Count == 0)
            return null;
        var covered = new bool[checked(cell.Width * cell.Height)];
        foreach (var run in literalInk)
        {
            if (run.Width <= 0 || run.Height != 1 || !cell.Contains(run)) return null;
            Array.Fill(covered, true, (run.Y - cell.Y) * cell.Width + run.X - cell.X, run.Width);
        }

        int background = reviewedBackground.ToArgb() & 0xffffff;
        var snapshot = new int[covered.Length];
        for(int y=0;y<cell.Height;y++)
        for(int x=0;x<cell.Width;x++)
        {
            int i=y*cell.Width+x;
            int pixel=reference.GetPixel(cell.X+x,cell.Y+y).ToArgb() & 0xffffff;
            // Audit the physical paint footprint, including faint outline ink.
            // This does not judge whether translations or two captures mean the same thing.
            if ((pixel != background) != covered[i]) return null;
            snapshot[i] = pixel;
        }
        return new(frame, cell, snapshot);
    }

    internal bool CoversCurrent(FrameIdentity frame, Bitmap original)
    {
        if (Frame != frame || original.Size != frame.SourceSize) return false;
        for (int y=0;y<Bounds.Height;y++)
        for (int x=0;x<Bounds.Width;x++)
            if ((original.GetPixel(Bounds.X+x,Bounds.Y+y).ToArgb() & 0xffffff) != reviewedPixels[y*Bounds.Width+x])
                return false;
        return true;
    }
}

/// <summary>Grant paint only inside positively verified text in the supplied capture.
/// The same clip is consumed by erase, translated text, and the presentation shape.
/// A numeric recognition score supplies protection evidence only.</summary>
internal sealed class FramePaintSafety : IDisposable
{
    private readonly Region clip;
    internal FrameIdentity Identity { get; }

    private FramePaintSafety(FrameIdentity identity, Region clip)
    {
        Identity = identity;
        this.clip = clip;
    }

    internal static FramePaintSafety For(FrameIdentity expected, FrameIdentity evidence, Bitmap original,
        IReadOnlyList<FrameInk> marks, IReadOnlyList<ReviewedLiteral> literals)
    {
        var allowed = new Region();
        allowed.MakeEmpty();
        if (!expected.IsValid || expected != evidence || original == null || original.Size != expected.SourceSize ||
            marks == null || literals == null)
            return new(expected, allowed);

        var source = new Rectangle(Point.Empty, expected.SourceSize);
        // Any invalid proof closes the entire gate. Do not silently drop a malformed hole.
        if (marks.Any(mark => mark == null || mark.Bounds.Width <= 0 || mark.Bounds.Height <= 0 ||
            !source.Contains(mark.Bounds) || !Enum.IsDefined(mark.Use) ||
            mark.InkRuns?.Any(run => run.Width <= 0 || run.Height <= 0 || !mark.Bounds.Contains(run)) == true))
            return new(expected, allowed);

        using var requested = new Region();
        requested.MakeEmpty();
        foreach (var mark in marks)
            if (mark.Use == InkUse.ReplaceableText)
                requested.Union(Rectangle.Intersect(mark.Bounds, expected.SourceCrop));

        foreach (var literal in literals)
            if (literal?.CoversCurrent(expected, original) == true)
                allowed.Union(literal.Bounds);
        allowed.Intersect(requested);

        // Protect the whole tight support bounds, including inter-digit and outline pixels.
        // The recorded runs are evidence, not a narrower clipping contract.
        foreach (var mark in marks)
            if (mark.Use != InkUse.ReplaceableText)
                allowed.Exclude(mark.Bounds);
        return new(expected, allowed);
    }

    internal Region CurrentClip(FrameIdentity current)
    {
        if (current == Identity)
            return clip.Clone();
        var none = new Region();
        none.MakeEmpty();
        return none;
    }

    public void Dispose() => clip.Dispose();
}

internal enum ContentRole { Literal, IndependentNumber }

internal sealed record ContentField(string Id, ContentRole Role, string Readout);
internal sealed record ContentIdentity(string Scope, string Event, ContentField[] Fields)
{
    // The caller establishes the event and field roles from the matched current source.
    // Neither the numeric classifier nor saved coordinates establish those roles.
    internal bool CanReuse(ContentIdentity current)
    {
        if (current == null || string.IsNullOrWhiteSpace(Scope) || string.IsNullOrWhiteSpace(Event) ||
            !StringComparer.Ordinal.Equals(Scope, current.Scope) || !StringComparer.Ordinal.Equals(Event, current.Event) ||
            Fields is not { Length: > 0 } || current.Fields == null || Fields.Length != current.Fields.Length)
            return false;

        bool anchored = false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < Fields.Length; i++)
        {
            var earlier = Fields[i];
            var later = current.Fields[i];
            if (earlier == null || later == null || string.IsNullOrWhiteSpace(earlier.Id) || !ids.Add(earlier.Id) ||
                !StringComparer.Ordinal.Equals(earlier.Id, later.Id) || earlier.Role != later.Role)
                return false;
            if (earlier.Role == ContentRole.IndependentNumber)
            {
                if (earlier.Readout is not { Length: > 0 } || later.Readout is not { Length: > 0 } ||
                    !earlier.Readout.All(char.IsAsciiDigit) || !later.Readout.All(char.IsAsciiDigit))
                    return false;
            }
            else if (earlier.Role == ContentRole.Literal)
            {
                if (string.IsNullOrWhiteSpace(earlier.Readout) || !StringComparer.Ordinal.Equals(earlier.Readout, later.Readout))
                    return false;
                anchored = true;
            }
            else return false;
        }
        return anchored;
    }
}

