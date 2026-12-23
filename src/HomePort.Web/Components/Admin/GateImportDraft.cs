using HomePort.Web.Gate.Proxy;

namespace HomePort.Web.Components.Admin;

/// <summary>
/// What the import panel (<see cref="GateImportPanel"/>) holds: the pasted text or uploaded file, the preview of it, and
/// whether Apply is allowed. Apply only ever sends the very source that was previewed without problems, and nothing
/// while a preview, an upload or an apply is still running.
/// </summary>
internal sealed class GateImportDraft
{
    private string? _previewed;

    public string? Text { get; private set; }

    /// <summary>An uploaded file's text; it stays on the server and wins over <see cref="Text"/>.</summary>
    public string? FileText { get; private set; }

    public string? FileName { get; private set; }

    public GateImportPlan? Plan { get; private set; }

    public bool Busy { get; private set; }

    public bool Applied { get; private set; }

    public string Source => FileText ?? Text ?? string.Empty;

    public bool CanPreview => !Busy && !string.IsNullOrWhiteSpace(Source);

    public bool CanApply => !Busy && !Applied && Plan is { Errors.Count: 0 } && _previewed == Source && !NothingToApply;

    public bool NothingToApply => Plan is { Errors.Count: 0, LanChange: null } plan && plan.Changes.All(c => c.Action == "No change");

    public void SetText(string? text)
    {
        Text = text;
        Invalidate();
    }

    public void ClearFile()
    {
        (FileText, FileName) = (null, null);
        Invalidate();
    }

    /// <summary>A file was picked: until it has been read, neither the old file nor its preview may be applied.</summary>
    public void StartUpload()
    {
        Busy = true;
        (FileText, FileName) = (null, null);
        Plan = null;
        _previewed = null;
        Applied = false;
    }

    /// <summary>
    /// A file was picked and refused before it was read (too big): the file held before and its preview go as well, so
    /// Apply can't send what the person no longer sees as chosen.
    /// </summary>
    public void Reject()
    {
        StartUpload();
        Done();
    }

    public void FinishUpload(string name, string text)
    {
        (FileText, FileName) = (text, name);
        Invalidate();
    }

    /// <summary>Starts a preview of the current source and returns it.</summary>
    public string StartPreview()
    {
        Busy = true;
        return Source;
    }

    public void FinishPreview(string previewed, GateImportPlan? plan)
    {
        (_previewed, Plan, Applied) = (previewed, plan, false);
    }

    /// <summary>Starts applying the previewed source; null when Apply isn't allowed now.</summary>
    public string? StartApply()
    {
        if (!CanApply)
        {
            return null;
        }

        Busy = true;
        return Source;
    }

    public void FinishApply(GateImportPlan? plan)
    {
        if (plan is not null)
        {
            Plan = plan;
            Applied = plan.Errors.Count == 0;
        }
    }

    /// <summary>Ends whatever <see cref="StartUpload"/>, <see cref="StartPreview"/> or <see cref="StartApply"/> began.</summary>
    public void Done() => Busy = false;

    private void Invalidate()
    {
        if (Source != _previewed)
        {
            Plan = null;
            Applied = false;
        }
    }
}
