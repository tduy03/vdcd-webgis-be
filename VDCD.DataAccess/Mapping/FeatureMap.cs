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
	internal class FeatureMap : IEntityTypeConfiguration<Feature>
	{
		public void Configure(EntityTypeBuilder<Feature> builder)
		{
			builder.ToTable("features");
			builder.HasKey(x => x.Id);

			builder.Property(x => x.Id)
				   .HasColumnName("id");

			builder.Property(x => x.LayerId)
				   .HasColumnName("layer_id");

			builder.Property(x => x.Properties)
				   .HasColumnName("properties")
				   .HasColumnType("jsonb");

			builder.Property(x => x.Geom)
				   .HasColumnName("geom")
				   .HasColumnType("geometry");
		}
	}
}
