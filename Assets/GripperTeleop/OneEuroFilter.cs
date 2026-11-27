using UnityEngine;

// 1€ filter (Casiez et al., CHI 2012): low-pass whose cutoff rises with signal speed,
// so slow motion is smoothed strongly and fast motion keeps little lag.
public class OneEuroFilter
{
    private bool initialized;
    private float previousValue;
    private float previousDerivative;
    private float previousTime;

    public void Reset()
    {
        initialized = false;
    }

    /// <param name="minCutoff">Cutoff (Hz) when the signal is still; lower = smoother.</param>
    /// <param name="beta">How fast the cutoff rises with speed; higher = less lag.</param>
    /// <param name="derivativeCutoff">Cutoff (Hz) for the speed estimate.</param>
    public float Filter(float value, float time, float minCutoff, float beta, float derivativeCutoff = 1f)
    {
        if (!initialized)
        {
            initialized = true;
            previousValue = value;
            previousDerivative = 0f;
            previousTime = time;
            return value;
        }

        float dt = time - previousTime;
        if (dt <= 1e-5f)
            return previousValue;
        previousTime = time;

        float derivative = (value - previousValue) / dt;
        previousDerivative = Mathf.Lerp(previousDerivative, derivative, Alpha(dt, derivativeCutoff));

        float cutoff = minCutoff + beta * Mathf.Abs(previousDerivative);
        previousValue = Mathf.Lerp(previousValue, value, Alpha(dt, cutoff));
        return previousValue;
    }

    private static float Alpha(float dt, float cutoff)
    {
        float tau = 1f / (2f * Mathf.PI * cutoff);
        return 1f / (1f + tau / dt);
    }
}
