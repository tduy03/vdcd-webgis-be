using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using VDCD.Entities.Entities;

namespace VDCD.DataAccess.Mapping
{
	public class UserMap : IEntityTypeConfiguration<User>
	{
		public void Configure(EntityTypeBuilder<User> builder)
		{
			// Map to the Oracle schema/table (unquoted uppercase identifiers)
			builder.ToTable("USERS");

			// Primary key
			builder.HasKey(x => x.Id);
			builder.Property(x => x.Id).HasColumnName("ID");

			// Map CLR properties to EXACT DB column names to avoid quoted identifier mismatches
			builder.Property(x => x.Username).HasColumnName("USERNAME").IsRequired();
			builder.Property(x => x.PasswordHash).HasColumnName("PASSWORD_HASH").IsRequired();
			builder.Property(x => x.Email).HasColumnName("EMAIL");
			builder.Property(x => x.FullName).HasColumnName("FULL_NAME");
			builder.Property(x => x.Phone).HasColumnName("PHONE");
			builder.Property(x => x.Status).HasColumnName("STATUS");
			builder.Property(x => x.CreatedAt).HasColumnName("CREATED_AT").HasColumnType("timestamptz");
			builder.Property(x => x.UpdatedAt).HasColumnName("UPDATED_AT").HasColumnType("timestamptz");
		}
	}
}
