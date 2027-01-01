using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using PackIt.Core;

namespace PackIt;

/// <summary>Shows the selected picture or text beside the list. It is read into memory, so nothing gets on the disk.</summary>
internal sealed class PreviewPane : Panel
{
    private const int MostPicture = 64 << 20; // bytes to read
    private const long MostPixels = 120_000_000; // a small file can hold a picture that takes gigabytes of memory

    private static readonly HashSet<string> Pictures = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".gif", ".bmp", ".dib", ".tif", ".tiff", ".ico", ".webp", ".heic", ".heif", ".avif", ".wmf", ".emf" };

    private readonly PictureView _picture = new() { Dock = DockStyle.Fill };
    private readonly TextBox _text = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, BorderStyle = BorderStyle.None, MaxLength = 0 };
    private readonly Label _note = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = SystemColors.GrayText, UseMnemonic = false };
    private readonly Label _about = new() { Dock = DockStyle.Bottom, AutoEllipsis = true, UseMnemonic = false, ForeColor = SystemColors.GrayText, TextAlign = ContentAlignment.MiddleLeft };
    private CancellationTokenSource? _reading;
    private Task _work = Task.CompletedTask; // also what was stopped, but is still busy

    public PreviewPane()
    {
        AccessibleName = T("Preview");
        _text.Font = new Font("Consolas", SystemFonts.MessageBoxFont!.SizeInPoints);
        _text.AccessibleName = T("Preview of the text");
        _picture.AccessibleName = T("Preview of the picture");
        _about.Height = LogicalToDeviceUnits(24);
        BackColor = _text.BackColor = _note.BackColor = _picture.BackColor = SystemColors.Window;
        Controls.AddRange([_picture, _text, _note, _about]);
        Clear(T("Select a picture or a text to see it here"));
    }

    /// <summary>Shows nothing but this note.</summary>
    public void Clear(string note)
    {
        _reading?.Cancel();
        _reading = null;
        Show(_note);
        (_note.Text, _about.Text, _text.Text) = (note, "", "");
        _picture.SetPicture(null);
    }

    /// <summary>Stops reading. The task ends once the archive is closed, which can take a moment.</summary>
    public Task Stop()
    {
        _reading?.Cancel();
        _reading = null;
        return _work;
    }

    private void Show(Control visible)
    {
        foreach (var control in new Control[] { _picture, _text, _note }) control.Visible = control == visible;
    }

    /// <summary>Reads a file and shows it. Another call before that is done takes its place.</summary>
    /// <param name="read">Reads at most this many bytes from the start of the file. It runs on another thread.</param>
    public async void Show(string name, string about, Func<int, CancellationToken, byte[]> read)
    {
        Clear("");
        var reading = _reading = new CancellationTokenSource();
        var isPicture = Pictures.Contains(Path.GetExtension(name));
        string? problem = null;
        try
        {
            await Task.Delay(120, reading.Token); // whoever walks through the list with the arrow keys does not stop at every file
            var work = Task.Run<object?>(() =>
            {
                var data = read(isPicture ? MostPicture : PlainText.Most, reading.Token);
                return isPicture ? ToPicture(data) : PlainText.From(data);
            }, reading.Token);
            _work = Task.WhenAll(_work, work.ContinueWith(_ => { }, TaskScheduler.Default));
            if (await Task.WhenAny(work, Task.Delay(300)) != work && !reading.IsCancellationRequested && !IsDisposed) _note.Text = T("Loading...");
            var content = await work;
            if (reading.IsCancellationRequested || IsDisposed)
            {
                (content as Bitmap)?.Dispose();
                return;
            }
            if (content is Bitmap picture)
            {
                _picture.SetPicture(picture);
                Show(_picture);
                about = $"{picture.Tag}   |   {about}";
            }
            else if (content is string text)
            {
                _text.Text = text;
                Show(_text);
            }
            else problem = T("There is no preview for this type of file");
        }
        catch (OperationCanceledException) { return; }
        catch (ArchivePasswordException) { problem = T("This file is protected. Open or extract it to enter the password."); }
        catch (Exception ex) when (isPicture && ex is ArgumentException or ExternalException or OutOfMemoryException) { problem = T("This picture cannot be shown"); } // what the picture library throws
        catch (Exception ex) when (Messages.IsForUser(ex)) { problem = ex.Message; }
        finally { reading.Dispose(); }
        if (IsDisposed || _reading != reading) return;
        _reading = null;
        if (problem is not null) _note.Text = problem;
        _about.Text = about;
    }

    // ---- Pictures ----

    private static Bitmap ToPicture(byte[] data)
    {
        const int orientation = 0x112, largest = 2400;
        using var stream = new MemoryStream(data);
        using var image = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: false);
        if ((long)image.Width * image.Height > MostPixels) throw new ArchiveException(T("This picture is too large for a preview"));
        var size = $"{image.Width} × {image.Height}";
        // Phones store how the camera was held instead of turning the picture.
        if (image.PropertyIdList.Contains(orientation) && image.GetPropertyItem(orientation)?.Value is [>= 2 and <= 8 and var turn, ..])
        {
            image.RotateFlip(turn switch
            {
                2 => RotateFlipType.RotateNoneFlipX, 3 => RotateFlipType.Rotate180FlipNone, 4 => RotateFlipType.Rotate180FlipX, 5 => RotateFlipType.Rotate90FlipX,
                6 => RotateFlipType.Rotate90FlipNone, 7 => RotateFlipType.Rotate270FlipX, _ => RotateFlipType.Rotate270FlipNone,
            });
            if (turn >= 5) size = $"{image.Width} × {image.Height}";
        }
        var scale = Math.Min(1, (double)largest / Math.Max(image.Width, image.Height));
        var picture = Scale(image, scale);
        picture.Tag = size;
        return picture;
    }

    private static Bitmap Scale(Image image, double scale)
    {
        var bitmap = new Bitmap(Math.Max(1, (int)(image.Width * scale)), Math.Max(1, (int)(image.Height * scale)), System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bitmap);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(image, new Rectangle(Point.Empty, bitmap.Size), 0, 0, image.Width, image.Height, GraphicsUnit.Pixel);
        return bitmap;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _reading?.Cancel();
        base.Dispose(disposing);
    }
}

/// <summary>Shows a picture as large as there is space for, but not larger than it is.</summary>
internal sealed class PictureView : Control
{
    private Bitmap? _shown;

    public PictureView() => SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);

    /// <summary>This control gets rid of the picture once it has another one.</summary>
    public void SetPicture(Bitmap? picture)
    {
        _shown?.Dispose();
        _shown = picture;
        Invalidate();
    }

    /// <summary>Where the picture is in this control.</summary>
    internal Rectangle Area
    {
        get
        {
            if (_shown is null || Width < 8 || Height < 8) return Rectangle.Empty;
            var scale = Math.Min(1, Math.Min((double)Width / _shown.Width, (double)Height / _shown.Height));
            var size = new Size(Math.Max(1, (int)(_shown.Width * scale)), Math.Max(1, (int)(_shown.Height * scale)));
            return new Rectangle((Width - size.Width) / 2, (Height - size.Height) / 2, size.Width, size.Height);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (_shown is null || Area is not { IsEmpty: false } area) return;
        e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        e.Graphics.DrawImage(_shown, area, 0, 0, _shown.Width, _shown.Height, GraphicsUnit.Pixel);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _shown?.Dispose();
        base.Dispose(disposing);
    }
}
