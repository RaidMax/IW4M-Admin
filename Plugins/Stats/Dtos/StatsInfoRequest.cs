namespace Stats.Dtos
{
    public class StatsInfoRequest
    {
        /// <summary>
        /// client identifier
        /// </summary>
        public int? ClientId { get; set; }
        public string? ServerEndpoint { get; set; }

        /// <summary>
        /// Only this performance bucket. Lower case as in the database, and null for no filter
        /// </summary>
        public string PerformanceBucketCode
        {
            get;
            init => field = string.IsNullOrWhiteSpace(value) ? null : value.ToLowerInvariant();
        }
    }
}
