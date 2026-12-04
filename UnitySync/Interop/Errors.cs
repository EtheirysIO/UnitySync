using System;
using System.Reflection;

namespace UnitySync.Interop;

internal static class Errors
{
    /// <summary>The exception worth showing: unwraps AggregateException (tasks) and TargetInvocationException (reflection).</summary>
    public static Exception Unwrap(Exception ex)
    {
        while (true)
        {
            switch (ex)
            {
                case AggregateException agg when agg.Flatten().InnerException is { } inner:
                    ex = inner;
                    break;
                case TargetInvocationException { InnerException: { } inner }:
                    ex = inner;
                    break;
                default:
                    return ex;
            }
        }
    }
}
