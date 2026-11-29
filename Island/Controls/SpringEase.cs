using System;
using System.Windows.Media.Animation;

namespace Island.Controls;

/// <summary>Damped spring: overshoots slightly and settles, like iOS island morphs.</summary>
public sealed class SpringEase : IEasingFunction
{
    readonly double _damping, _frequency;

    public SpringEase(double damping, double frequency)
    {
        _damping = damping;
        _frequency = frequency;
    }

    public double Ease(double t) => t >= 1 ? 1 : 1 - Math.Exp(-_damping * t) * Math.Cos(_frequency * t);
}
