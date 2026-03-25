using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VDCD.Entities.Entities;

namespace VDCD.DataAccess.Mapping
{
	public class ProjectMap : IEntityTypeConfiguration<Project>
	{
		public void Configure(EntityTypeBuilder<Project> builder)
		{
			builder.ToTable("projects");
			builder.HasKey(x => x.Id);

			builder.Property(x => x.Id)
				   .HasColumnName("id");

			builder.Property(x => x.Name)
				   .HasColumnName("name")
				   .IsRequired();

			builder.Property(x => x.Description)
				   .HasColumnName("description");

			builder.Property(x => x.Status)
				   .HasColumnName("status")
				   .HasMaxLength(20)
				   .HasDefaultValue("active");
			builder.Property(x => x.CreatedAt)
				   .HasColumnName("created_at")
				   .HasDefaultValueSql("NOW()");
		}
	}
}
