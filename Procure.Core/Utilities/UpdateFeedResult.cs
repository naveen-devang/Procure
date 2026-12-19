namespace Procure.Utilities
{
    /// <summary>NetSparkle's update-check status, mirrored so Core can decide without referencing NetSparkle.</summary>
    public enum NetSparkleStatus { UpdateAvailable, UpdateNotAvailable, UserSkipped, CouldNotDetermine }

    public enum FeedOutcome { Available, UpToDate, Failed }

    public static class UpdateFeedResult
    {
        /// <summary>An unreachable or untrusted update list is a failure - a background check stays quiet about
        /// it, Settings says so - and is never "up to date". A list that does not exist yet (404) is.</summary>
        public static FeedOutcome Classify(NetSparkleStatus status, bool feedMissing) => status switch
        {
            NetSparkleStatus.UpdateAvailable => FeedOutcome.Available,
            NetSparkleStatus.CouldNotDetermine => feedMissing ? FeedOutcome.UpToDate : FeedOutcome.Failed,
            _ => FeedOutcome.UpToDate,
        };
    }
}
