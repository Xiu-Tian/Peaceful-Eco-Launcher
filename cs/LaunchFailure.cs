using System;
using System.Collections.Generic;
using System.ComponentModel;
using Geode.Core;

namespace Pel
{
    internal static class LaunchFailure
    {
        // Build diagnostics from codes only. Exception messages may contain
        // paths, authenticated URLs, JVM arguments or player information.
        internal static void Add(IDictionary<string, object> fields, string stage, Exception error, bool deadline = false)
        {
            var root = error.GetBaseException();
            var http = Downloader.FindHttpStatusException(error);
            var win32 = root as Win32Exception;
            bool sharing = root.HResult == unchecked((int)0x80070020) || root.HResult == unchecked((int)0x80070021);
            fields["failureStage"] = stage;
            fields["errorType"] = error.GetType().Name;
            fields["rootErrorType"] = root.GetType().Name;
            fields["errorCode"] = "0x" + root.HResult.ToString("X8");
            if (win32 != null) fields["nativeError"] = win32.NativeErrorCode;
            if (http != null) fields["httpStatus"] = http.Status;
            fields["retryable"] = deadline || sharing || FileTransfer.IsRetryableNetworkFailure(error);
        }

        internal static void Warn(string category, string stage, Exception error)
        {
            var fields = new Dictionary<string, object>();
            Add(fields, stage, error);
            Log.Warn("[" + category + "] " + Json.Stringify(fields));
        }
    }
}
