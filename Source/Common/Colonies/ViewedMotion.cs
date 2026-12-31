using System;
using System.Collections.Generic;

namespace Multiplayer.Common;

/// <summary>
/// Updates arrive in steps and not evenly. To move smoothly between them, everything is shown slightly late: this tells
/// which moment of the owner's time to show. All times are in seconds.
/// </summary>
public class ViewClock
{
    private const double MinDelay = 0.2;
    private const double MaxDelay = 1.2;
    private const double MaxCorrection = 0.15;

    private bool started;
    private double offset;
    private double lastOwnerTime;
    private double shownLag;
    private double lastShown;

    /// Average time between updates
    public double Interval { get; private set; } = 0.1;

    public double Delay => Math.Min(Math.Max(Interval * 1.5 + 0.05, MinDelay), MaxDelay);

    /// Longer pauses without an update mean that nothing moved
    public double MaxGap => Math.Max(0.25, Interval * 2.5);

    public void OnUpdate(double ownerTime, double now)
    {
        var newOffset = now - ownerTime;

        // The fastest update shows the real difference, others were held up on the way
        if (!started || newOffset < offset || newOffset > offset + 5)
            offset = newOffset;
        else
            offset += (newOffset - offset) * 0.02;

        var interval = ownerTime - lastOwnerTime;
        if (started && interval is > 0 and < 3)
            Interval += (interval - Interval) * 0.1;

        lastOwnerTime = ownerTime;
        started = true;
    }

    /// Corrections are spread out, otherwise everything would visibly jump
    public double TimeToShow(double now)
    {
        var target = offset + Delay;
        var maxStep = Math.Max(0, now - lastShown) * MaxCorrection;

        if (lastShown == 0 || Math.Abs(target - shownLag) > MaxDelay)
            shownLag = target;
        else
            shownLag += Math.Min(Math.Max(target - shownLag, -maxStep), maxStep);

        lastShown = now;
        return now - shownLag;
    }
}

/// The way of a pawn on a watched map
public class ViewedMotion
{
    public record struct Sample(double time, float x, float z, byte rotation);

    // Nobody walks that far between two updates
    private const float TeleportDistance = 12f;
    private const double StepTime = 0.1;

    private readonly List<Sample> samples = [];

    public void Add(Sample sample, double maxGap)
    {
        if (samples.Count > 0)
        {
            var last = samples[samples.Count - 1];
            if (sample.time <= last.time)
            {
                samples[samples.Count - 1] = sample with { time = last.time };
                return;
            }

            var teleported = Math.Abs(sample.x - last.x) + Math.Abs(sample.z - last.z) > TeleportDistance;
            if (teleported)
                samples.Add(last with { time = sample.time - Math.Min(0.001, (sample.time - last.time) / 2) });
            // Stood still until just now
            else if (sample.time - last.time > maxGap)
                samples.Add(last with { time = sample.time - StepTime });
        }

        samples.Add(sample);
    }

    /// Times have to be increasing
    public Sample At(double time)
    {
        while (samples.Count > 1 && samples[1].time <= time)
            samples.RemoveAt(0);

        var from = samples[0];
        if (samples.Count == 1 || time <= from.time) return from;

        var to = samples[1];
        var part = (float)((time - from.time) / (to.time - from.time));
        return new Sample(time, from.x + (to.x - from.x) * part, from.z + (to.z - from.z) * part, to.rotation);
    }
}
