using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace VDCD.DataAccess
{
	public class AppDbContext : DbContext
	{
		public AppDbContext(DbContextOptions<AppDbContext> options)
		: base(options) { }

		protected override void OnModelCreating(ModelBuilder modelBuilder)
		{
			// Ensure EF targets the correct Oracle schema (owner)
			//modelBuilder.HasDefaultSchema("VDCD");
			foreach (var entityType in modelBuilder.Model.GetEntityTypes())
			{
				foreach (var property in entityType.GetProperties()
					.Where(p => p.ClrType == typeof(DateTime) || p.ClrType == typeof(DateTime?)))
				{
					// Cách 1: Ignore hẳn
					// entityType.RemoveProperty(property.Name);

					// Cách 2: Set default value là UTC now
					property.SetDefaultValueSql("NOW() AT TIME ZONE 'UTC'");
				}
			}
			modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);

			base.OnModelCreating(modelBuilder);
		}
	}
}
