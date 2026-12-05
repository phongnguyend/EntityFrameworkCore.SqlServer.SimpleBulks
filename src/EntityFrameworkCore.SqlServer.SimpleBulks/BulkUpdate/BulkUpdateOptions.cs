using System;

namespace EntityFrameworkCore.SqlServer.SimpleBulks.BulkUpdate;

public class BulkUpdateOptions : BulkOptions
{
    public static readonly BulkUpdateOptions DefaultOptions = new BulkUpdateOptions();

    public bool CreateIndexOnTempTable { get; set; }

    public string Collation { get; set; } = Constants.DefaultCollation;

    public Func<SetClauseContext, string> ConfigureSetClause { get; set; }
}
