using Ant0nRocket.Lib.Dodb.DbContexts;
using Ant0nRocket.Lib.Dodb.Tests.Model;
using Ant0nRocket.Lib.IO;
using Ant0nRocket.Lib.Logging;

using Microsoft.EntityFrameworkCore;
using System.IO;

namespace Ant0nRocket.Lib.Dodb.Tests.Contexts
{
    public class TestDbContext : DodbContextBase
    {
        private static bool _databaseRecteated = false;

        public DbSet<User> Users { get; set; }

        public TestDbContext()
        {
            if (!_databaseRecteated)
            {
                Database.EnsureDeleted();
                Database.EnsureCreated();
                _databaseRecteated = true;
            }
        }
        
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            base.OnConfiguring(optionsBuilder);

            var filePath = Path.Combine(FileSystemUtils.GetAppDataDirectoryName(), "TestDb.sqlite");

            optionsBuilder.UseSqlite($"Filename='{filePath}'");
            optionsBuilder.EnableSensitiveDataLogging(true);
            //optionsBuilder.LogTo(_logger.LogEF);
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
        }

    }
}
