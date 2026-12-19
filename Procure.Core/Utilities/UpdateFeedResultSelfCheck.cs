using System;
using System.Diagnostics;

namespace Procure.Utilities
{
    /// <summary>
    /// Guards <see cref="UpdateFeedResult"/>: a check that could not reach or trust the update list is a
    /// failure, never "up to date" - except a list that does not exist yet (404), which is the normal
    /// state while the newest release is the move release. Run with PROCURE_SELFCHECK=1.
    /// </summary>
    internal static class UpdateFeedResultSelfCheck
    {
        public static void Run()
        {
            Check(UpdateFeedResult.Classify(NetSparkleStatus.CouldNotDetermine, feedMissing: false) == FeedOutcome.Failed,
                "an unreachable or untrusted list is a failure");
            Check(UpdateFeedResult.Classify(NetSparkleStatus.CouldNotDetermine, feedMissing: true) == FeedOutcome.UpToDate,
                "no list published yet means no update");
            Check(UpdateFeedResult.Classify(NetSparkleStatus.UpdateNotAvailable, feedMissing: false) == FeedOutcome.UpToDate,
                "nothing newer is up to date");
            Check(UpdateFeedResult.Classify(NetSparkleStatus.UserSkipped, feedMissing: false) == FeedOutcome.UpToDate,
                "a skipped version is not offered (Procure never skips one)");
            Check(UpdateFeedResult.Classify(NetSparkleStatus.UpdateAvailable, feedMissing: false) == FeedOutcome.Available,
                "a newer version is offered");
            Debug.WriteLine("UPDATE FEED RESULT SELF-CHECKS PASSED");
            CrashLog.Write("UPDATE FEED RESULT SELF-CHECKS PASSED");
        }

        private static void Check(bool ok, string what)
        {
            if (ok) return;
            CrashLog.Write("UPDATE FEED RESULT SELF-CHECKS FAILED: " + what);
            throw new InvalidOperationException("Update feed result: " + what);
        }
    }
}
