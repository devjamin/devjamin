using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace devjamin.Models
{
	public class BlogDbContext(DbContextOptions<BlogDbContext> options) : IdentityDbContext<ApplicationUser>(options)
	{
		public DbSet<BlogPost> BlogPosts { get; set; }
		public DbSet<BlogMedia> BlogMedia { get; set; }
		public DbSet<BlogTag> BlogTags { get; set; }
		public DbSet<BlogPostSlugHistory> BlogPostSlugHistory { get; set; }

		protected override void OnModelCreating(ModelBuilder builder)
		{
			base.OnModelCreating(builder);

			// Slugs come from URLs. MariaDB compared them without regard to case, so
			// /Article/My-Post found my-post; keep that on Postgres with a
			// case-insensitive collation on the columns a URL is looked up in.
			builder.HasCollation("case_insensitive", locale: "und-u-ks-level2", provider: "icu", deterministic: false);
			builder.Entity<BlogPost>().Property(p => p.Slug).UseCollation("case_insensitive");
			builder.Entity<BlogPostSlugHistory>().Property(h => h.OldSlug).UseCollation("case_insensitive");

			// Configure one-to-many relationship between BlogPost and BlogMedia
			builder.Entity<BlogPost>()
				.HasOne<ApplicationUser>(p => p.Author)
				.WithMany()
				.HasForeignKey(p => p.AuthorId)
				.IsRequired();

			// Configure many-to-many relationship between BlogPost and BlogTag
			builder.Entity<BlogPost>()
				.HasMany(p => p.Tags)
				.WithMany(t => t.BlogPosts)
				.UsingEntity(j => j.ToTable("BlogPostTags"));
		}
	}
}