using System;
using Data.Context;
using Data.Extensions;
using Microsoft.EntityFrameworkCore;

namespace Data.MigrationContext
{
    public class SqliteDatabaseContext : DatabaseContext
    {
        public SqliteDatabaseContext()
        {
            if (!MigrationExtensions.IsMigration)
            {
                throw new InvalidOperationException();
            }
        }
        
        public SqliteDatabaseContext(DbContextOptions options) : base(options)
        {
            
        }
        
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            if (MigrationExtensions.IsMigration)
            {
                optionsBuilder.UseSqlite("Data Source=IW4MAdmin_Migration.db")
                    .EnableDetailedErrors(true)
                    .EnableSensitiveDataLogging(true);
            }
        }

        // SQLite can't order or compare a DateTimeOffset, so they are stored as numbers that sort by time
        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            base.ConfigureConventions(configurationBuilder);
            configurationBuilder.Properties<DateTimeOffset>().HaveConversion<UtcDateTimeOffsetToBinaryConverter>();
        }
    }
}