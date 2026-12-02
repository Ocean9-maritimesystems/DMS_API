using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace DMS.Data.EF.Models.OtherDocument;

/// <summary>
/// An office role an Other Documents folder is given to (office only, not sent to the vessels). A folder with active
/// rows is seen and managed only by users of those roles (and administrators); a folder without rows follows its parent.
/// A role taken off a folder is kept with IsDisabled = 1.
/// </summary>
[Table("OtherDocument_FolderRole")]
public sealed class OtherDocument_FolderRole
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    [Column("OtherDocument_FolderRoleID")]
    public long OtherDocument_FolderRoleID { get; set; }
    public string Origin { get; set; } = null!;
    public int VesselID { get; set; }
    public long OtherDocument_FolderID { get; set; }
    public string UserRole { get; set; } = null!;
    public string? CreatedBy { get; set; }
    public DateTime? CreatedOn { get; set; }
    public int? IsDisabled { get; set; }
}
