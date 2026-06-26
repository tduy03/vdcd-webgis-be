using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using VDCD.Entities.Entities;

namespace VDCD.DataAccess.Mapping
{
	public class ActivityLogMap : IEntityTypeConfiguration<ActivityLog>
	{
		public void Configure(EntityTypeBuilder<ActivityLog> builder)
		{
			// Map to the Oracle table (unquoted uppercase identifiers)
			builder.ToTable("ACTIVITY_LOGS");

			builder.HasKey(x => x.Id);
			builder.Property(x => x.Id).HasColumnName("ID");

			builder.Property(x => x.UserId).HasColumnName("USER_ID");
			builder.Property(x => x.Action).HasColumnName("ACTION").HasMaxLength(100).IsRequired();
			builder.Property(x => x.EntityName).HasColumnName("ENTITY_NAME").HasMaxLength(100);
			builder.Property(x => x.EntityId).HasColumnName("ENTITY_ID").HasMaxLength(100);
			builder.Property(x => x.Description).HasColumnName("DESCRIPTION").HasMaxLength(1000);
			builder.Property(x => x.IpAddress).HasColumnName("IP_ADDRESS").HasMaxLength(50);
			builder.Property(x => x.UserAgent).HasColumnName("USER_AGENT").HasMaxLength(500);
			builder.Property(x => x.CreatedAt).HasColumnName("CREATED_AT").HasColumnType("timestamptz");
		}
	}
}