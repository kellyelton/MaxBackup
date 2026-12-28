using System.ComponentModel.DataAnnotations;

namespace MaxBackup.ServiceApp
{
    public class BackupJobConfig
    {
        [Required]
        public string Name { get; set; } = "<!!NOT SET";

        [Required]
        public string Source { get; set; } = "<!!NOT SET";

        [Required]
        public string Destination { get; set; } = "<!!NOT SET";

        [Required]
        public string[] Include { get; set; } = Array.Empty<string>();

        [Required]
        public string[] Exclude { get; set; } = Array.Empty<string>();

        /// <summary>
        /// Optional provider name. If set, Destination is a path relative to the
        /// provider's container/prefix. If null, Destination is a local filesystem path.
        /// </summary>
        public string? Provider { get; set; }

        public string? SmbCredentialId { get; set; }

        /// <summary>
        /// Optional fixed concurrency cap for this job. When null (default), MaxBackup uses
        /// adaptive concurrency to tune itself to the active source and destination hardware.
        /// </summary>
        public int? MaxConcurrency { get; set; }

        public IReadOnlyDictionary<string, object> GetScope() {
            return new Dictionary<string, object> {
                ["Name"] = Name,
                ["Source"] = Source,
                ["Destination"] = Destination,
                ["Include"] = Include,
                ["Exclude"] = Exclude
            };
        }
    }
}
