using EntityFrameworkCore.SqlServer.SimpleBulks.Extensions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EntityFrameworkCore.SqlServer.SimpleBulks.BulkMerge;

public class BulkMergeBuilder<T>
{
    private TableInfor<T> _table;
    private IReadOnlyCollection<string> _mergeKeys;
    private IReadOnlyCollection<string> _updateColumnNames;
    private IReadOnlyCollection<string> _insertColumnNames;
    private string _outputIdColumn;
    private BulkMergeOptions _options = BulkMergeOptions.DefaultOptions;
    private readonly ConnectionContext _connectionContext;

    public BulkMergeBuilder(ConnectionContext connectionContext)
    {
        _connectionContext = connectionContext;
    }

    public BulkMergeBuilder<T> ToTable(TableInfor<T> table)
    {
        _table = table;

        _outputIdColumn = table?.OutputId?.Name;

        _mergeKeys = _table?.FlattenProperties(_mergeKeys) ?? _mergeKeys;
        _updateColumnNames = _table?.FlattenProperties(_updateColumnNames) ?? _updateColumnNames;
        _insertColumnNames = _table?.FlattenProperties(_insertColumnNames) ?? _insertColumnNames;

        return this;
    }

    public BulkMergeBuilder<T> WithId(IReadOnlyCollection<string> idColumns)
    {
        _mergeKeys = idColumns;
        _mergeKeys = _table?.FlattenProperties(_mergeKeys) ?? _mergeKeys;
        return this;
    }

    public BulkMergeBuilder<T> WithId(Expression<Func<T, object>> idSelector)
    {
        var idColumn = idSelector.Body.GetMemberName();
        _mergeKeys = string.IsNullOrEmpty(idColumn) ? idSelector.Body.GetMemberNames() : new List<string> { idColumn };
        _mergeKeys = _table?.FlattenProperties(_mergeKeys) ?? _mergeKeys;
        return this;
    }

    public BulkMergeBuilder<T> WithUpdateColumns(IReadOnlyCollection<string> updateColumnNames)
    {
        _updateColumnNames = updateColumnNames;
        _updateColumnNames = _table?.FlattenProperties(_updateColumnNames) ?? _updateColumnNames;
        return this;
    }

    public BulkMergeBuilder<T> WithUpdateColumns(Expression<Func<T, object>> updateColumnNamesSelector)
    {
        _updateColumnNames = updateColumnNamesSelector.Body.GetMemberNames().ToArray();
        _updateColumnNames = _table?.FlattenProperties(_updateColumnNames) ?? _updateColumnNames;
        return this;
    }

    public BulkMergeBuilder<T> WithInsertColumns(IReadOnlyCollection<string> insertColumnNames)
    {
        _insertColumnNames = insertColumnNames;
        _insertColumnNames = _table?.FlattenProperties(_insertColumnNames) ?? _insertColumnNames;
        return this;
    }

    public BulkMergeBuilder<T> WithInsertColumns(Expression<Func<T, object>> insertColumnNamesSelector)
    {
        _insertColumnNames = insertColumnNamesSelector.Body.GetMemberNames().ToArray();
        _insertColumnNames = _table?.FlattenProperties(_insertColumnNames) ?? _insertColumnNames;
        return this;
    }

    public BulkMergeBuilder<T> WithBulkOptions(BulkMergeOptions options)
    {
        _options = options ?? BulkMergeOptions.DefaultOptions;
        return this;
    }

    private PropertyInfo GetIdProperty()
    {
        return PropertiesCache<T>.GetProperty(_outputIdColumn);
    }

    private IReadOnlyCollection<string> GetKeys()
    {
        return _table.IncludeDiscriminator(_mergeKeys);
    }

    private string CreateIndex(string tableName)
    {
        return $"CREATE NONCLUSTERED INDEX [Idx_Id] ON {tableName} ({string.Join(",", GetKeys().Select(x => $"[{x.Replace("]", "]]")}]"))});";
    }

    private string CreateJoinCondition()
    {
        var keys = GetKeys();

        return string.Join(" and ", keys.Select(x =>
        {
            string collation = !string.IsNullOrEmpty(_options.Collation) && _table.GetProviderClrType(x) == typeof(string) ?
            $" collate {_options.Collation}" : string.Empty;
            return $"s.[{x}]{collation} = t.[{_table.GetDbColumnName(x)}]{collation}";
        }));
    }

    private string CreateJoinCondition(System.Data.DataTable dataTable)
    {
        var keys = GetKeys();

        return string.Join(" and ", keys.Select(x =>
        {
            string collation = !string.IsNullOrEmpty(_options.Collation) && dataTable.Columns[x].DataType == typeof(string) ?
            $" collate {_options.Collation}" : string.Empty;
            return $"s.[{x}]{collation} = t.[{_table.GetDbColumnName(x)}]{collation}";
        }));
    }

    private (string Clause, WhenNotMatchedBySourceAction? Action) CreateWhenNotMatchedBySourceClause()
    {
        if (_options.ConfigureWhenNotMatchedBySource == null)
        {
            return (null, null);
        }

        var context = new MergeContext
        {
            TableInfor = _table,
            TargetTableAlias = "t",
            SourceTableAlias = "s"
        };

        var action = _options.ConfigureWhenNotMatchedBySource(context);

        if (string.IsNullOrEmpty(action.ThenAction))
        {
            return (null, null);
        }

        var clause = new StringBuilder();
        clause.Append("WHEN NOT MATCHED BY SOURCE");

        if (!string.IsNullOrEmpty(action.AndCondition))
        {
            clause.Append($" AND {action.AndCondition}");
        }

        clause.AppendLine();
        clause.AppendLine($"    THEN {action.ThenAction}");

        return (clause.ToString(), action);
    }

    public BulkMergeResult Execute(IReadOnlyCollection<T> data)
    {
        if (data.Count == 1)
        {
            return SingleMerge(data.First());
        }

        var (whenNotMatchedBySourceClause, whenNotMatchedBySourceAction) = CreateWhenNotMatchedBySourceClause();

        if (!_updateColumnNames.Any() && !_insertColumnNames.Any() && string.IsNullOrEmpty(whenNotMatchedBySourceClause))
        {
            return new BulkMergeResult();
        }

        bool returnDbGeneratedId = _options.ReturnDbGeneratedId && !string.IsNullOrEmpty(_outputIdColumn) && _insertColumnNames.Any();

        var tempTableName = $"[#{Guid.NewGuid()}]";

        var propertyNames = _updateColumnNames.ToList();
        propertyNames.AddRange(_mergeKeys);
        propertyNames.AddRange(_insertColumnNames);
        propertyNames = propertyNames.Distinct().ToList();

        var dataTable = data.ToDataTable(new DataTableOptions
        {
            PropertyNames = propertyNames,
            ValueConverters = _table.ValueConverters,
            AddIndexNumberColumn = returnDbGeneratedId,
            Discriminator = _table.Discriminator
        });
        var sqlCreateTemptable = dataTable.GenerateTableDefinition(tempTableName, null, _table.ColumnTypeMappings);
        if (_options.CreateIndexOnTempTable)
        {
            sqlCreateTemptable += $"\n{CreateIndex(tempTableName)}";
        }


        var mergeStatementBuilder = new StringBuilder();

        var joinCondition = CreateJoinCondition(dataTable);

        var hint = _options.WithHoldLock ? " WITH (HOLDLOCK)" : string.Empty;

        mergeStatementBuilder.AppendLine($"MERGE {_table.SchemaQualifiedTableName}{hint} t");
        mergeStatementBuilder.AppendLine($"    USING {tempTableName} s");
        mergeStatementBuilder.AppendLine($"ON ({joinCondition})");

        if (_updateColumnNames.Any())
        {
            mergeStatementBuilder.AppendLine($"WHEN MATCHED");
            mergeStatementBuilder.AppendLine($"    THEN UPDATE SET");
            mergeStatementBuilder.AppendLine(string.Join("," + Environment.NewLine, _updateColumnNames.Select(x => "         " + CreateSetStatement(x, "t", "s"))));
        }

        if (_insertColumnNames.Any())
        {
            mergeStatementBuilder.AppendLine($"WHEN NOT MATCHED BY TARGET");
            mergeStatementBuilder.AppendLine($"    THEN INSERT ({_table.CreateDbColumnNames(_insertColumnNames, includeDiscriminator: true)})");
            mergeStatementBuilder.AppendLine($"         VALUES ({_table.CreateColumnNames(_insertColumnNames, "s", includeDiscriminator: true)})");
        }

        if (!string.IsNullOrEmpty(whenNotMatchedBySourceClause))
        {
            mergeStatementBuilder.Append(whenNotMatchedBySourceClause);
        }

        if (returnDbGeneratedId)
        {
            mergeStatementBuilder.AppendLine($"OUTPUT $action, inserted.[{_table.GetDbColumnName(_outputIdColumn)}], s.[{Constants.AutoGeneratedIndexNumberColumn}]");
        }
        else
        {
            mergeStatementBuilder.AppendLine($"OUTPUT $action");
        }

        mergeStatementBuilder.AppendLine(";");

        _connectionContext.EnsureOpen();

        Log($"Begin creating temp table:{Environment.NewLine}{sqlCreateTemptable}");
        using (var createTemptableCommand = _connectionContext.CreateTextCommand(sqlCreateTemptable, _options))
        {
            createTemptableCommand.ExecuteNonQuery();
        }
        Log("End creating temp table.");

        Log($"Begin executing SqlBulkCopy. TableName: {tempTableName}");
        _connectionContext.SqlBulkCopy(dataTable, tempTableName, null, _options);
        Log("End executing SqlBulkCopy.");

        var sqlMergeStatement = mergeStatementBuilder.ToString();

        Log($"Begin merging temp table:{Environment.NewLine}{sqlMergeStatement}");

        BulkMergeResult result = new();
        Dictionary<long, object> returnedIds = null;
        string outputIdDbColumnName = null;

        if (returnDbGeneratedId)
        {
            returnedIds = new Dictionary<long, object>();
            outputIdDbColumnName = _table.GetDbColumnName(_outputIdColumn);
        }

        using (var updateCommand = _connectionContext.CreateTextCommand(sqlMergeStatement, _options))
        {
            var actionParameters = whenNotMatchedBySourceAction?.Parameters.ToSqlParameterInfors() ?? [];
            foreach (var param in actionParameters)
            {
                updateCommand.Parameters.Add(param.Parameter);
            }
            LogParameters(actionParameters);

            using var reader = updateCommand.ExecuteReader();

            while (reader.Read())
            {
                var action = reader["$action"] as string;

                if (action == "INSERT")
                {
                    if (returnDbGeneratedId)
                    {
                        returnedIds[(reader[Constants.AutoGeneratedIndexNumberColumn] as long?).Value] = reader[outputIdDbColumnName];
                    }

                    result.InsertedRows++;
                }
                else if (action == "UPDATE")
                {
                    result.UpdatedRows++;
                }

                result.AffectedRows++;
            }
        }

        Log("End merging temp table.");

        if (returnDbGeneratedId)
        {
            var idProperty = GetIdProperty();

            long idx = 0;
            foreach (var row in data)
            {
                if (returnedIds.TryGetValue(idx, out object id))
                {
                    idProperty.SetValue(row, id);
                }

                idx++;
            }
        }

        return result;
    }

    public BulkMergeResult SingleMerge(T data)
    {
        var (whenNotMatchedBySourceClause, whenNotMatchedBySourceAction) = CreateWhenNotMatchedBySourceClause();

        if (!_updateColumnNames.Any() && !_insertColumnNames.Any() && string.IsNullOrEmpty(whenNotMatchedBySourceClause))
        {
            return new BulkMergeResult();
        }

        bool returnDbGeneratedId = _options.ReturnDbGeneratedId && !string.IsNullOrEmpty(_outputIdColumn) && _insertColumnNames.Any();

        var propertyNames = _updateColumnNames.ToList();
        propertyNames.AddRange(_mergeKeys);
        propertyNames.AddRange(_insertColumnNames);
        propertyNames = propertyNames.Distinct().ToList();

        var mergeStatementBuilder = new StringBuilder();

        var joinCondition = CreateJoinCondition();

        var parameterNames = _table.CreateParameterNames(propertyNames, includeDiscriminator: true);
        var columnNames = _table.CreateColumnNames(propertyNames, includeDiscriminator: true);

        var hint = _options.WithHoldLock ? " WITH (HOLDLOCK)" : string.Empty;

        mergeStatementBuilder.AppendLine($"MERGE {_table.SchemaQualifiedTableName}{hint} t");
        mergeStatementBuilder.AppendLine($"    USING (values ({parameterNames})) s({columnNames}) ");
        mergeStatementBuilder.AppendLine($"ON ({joinCondition})");

        if (_updateColumnNames.Any())
        {
            mergeStatementBuilder.AppendLine($"WHEN MATCHED");
            mergeStatementBuilder.AppendLine($"    THEN UPDATE SET");
            mergeStatementBuilder.AppendLine(string.Join("," + Environment.NewLine, _updateColumnNames.Select(x => "         " + CreateSetStatement(x, "t", "s"))));
        }

        if (_insertColumnNames.Any())
        {
            mergeStatementBuilder.AppendLine($"WHEN NOT MATCHED BY TARGET");
            mergeStatementBuilder.AppendLine($"    THEN INSERT ({_table.CreateDbColumnNames(_insertColumnNames, includeDiscriminator: true)})");
            mergeStatementBuilder.AppendLine($"         VALUES ({_table.CreateColumnNames(_insertColumnNames, "s", includeDiscriminator: true)})");
        }

        if (!string.IsNullOrEmpty(whenNotMatchedBySourceClause))
        {
            mergeStatementBuilder.Append(whenNotMatchedBySourceClause);
        }

        if (returnDbGeneratedId)
        {
            mergeStatementBuilder.AppendLine($"OUTPUT $action, inserted.[{_table.GetDbColumnName(_outputIdColumn)}]");
        }
        else
        {
            mergeStatementBuilder.AppendLine($"OUTPUT $action");
        }

        mergeStatementBuilder.AppendLine(";");

        _connectionContext.EnsureOpen();

        var sqlMergeStatement = mergeStatementBuilder.ToString();

        Log($"Begin merging temp table:{Environment.NewLine}{sqlMergeStatement}");

        BulkMergeResult result = new();
        string outputIdDbColumnName = null;

        if (returnDbGeneratedId)
        {
            outputIdDbColumnName = _table.GetDbColumnName(_outputIdColumn);
        }

        using (var updateCommand = _connectionContext.CreateTextCommand(sqlMergeStatement, _options))
        {
            LogParameters(_table.CreateSqlParameters(updateCommand, data, propertyNames, includeDiscriminator: true, autoAdd: true));

            var actionParameters = whenNotMatchedBySourceAction?.Parameters.ToSqlParameterInfors() ?? [];
            foreach (var param in actionParameters)
            {
                updateCommand.Parameters.Add(param.Parameter);
            }
            LogParameters(actionParameters);

            using var reader = updateCommand.ExecuteReader();

            while (reader.Read())
            {
                var action = reader["$action"] as string;

                if (action == "INSERT")
                {
                    if (returnDbGeneratedId)
                    {
                        var idProperty = GetIdProperty();
                        idProperty.SetValue(data, reader[outputIdDbColumnName]);
                    }

                    result.InsertedRows++;
                }
                else if (action == "UPDATE")
                {
                    result.UpdatedRows++;
                }

                result.AffectedRows++;
            }
        }

        Log("End merging temp table.");

        return result;
    }

    private string CreateSetStatement(string prop, string leftTable, string rightTable)
    {
        return _table.CreateSetClause(prop, leftTable, rightTable, _options.ConfigureSetClause);
    }

    private void Log(string message)
    {
        _options?.LogTo?.Invoke($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [BulkMerge]: {message}");
    }

    private void LogParameters(List<ParameterInfo> parameters)
    {
        if (_options?.LogTo == null)
        {
            return;
        }

        foreach (var parameter in parameters)
        {
            _options.LogTo?.Invoke($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [BulkMerge][Parameter]: {parameter}");
        }
    }

    public async Task<BulkMergeResult> ExecuteAsync(IReadOnlyCollection<T> data, CancellationToken cancellationToken = default)
    {
        if (data.Count == 1)
        {
            return await SingleMergeAsync(data.First(), cancellationToken);
        }

        var (whenNotMatchedBySourceClause, whenNotMatchedBySourceAction) = CreateWhenNotMatchedBySourceClause();

        if (!_updateColumnNames.Any() && !_insertColumnNames.Any() && string.IsNullOrEmpty(whenNotMatchedBySourceClause))
        {
            return new BulkMergeResult();
        }

        bool returnDbGeneratedId = _options.ReturnDbGeneratedId && !string.IsNullOrEmpty(_outputIdColumn) && _insertColumnNames.Any();

        var tempTableName = $"[#{Guid.NewGuid()}]";

        var propertyNames = _updateColumnNames.ToList();
        propertyNames.AddRange(_mergeKeys);
        propertyNames.AddRange(_insertColumnNames);
        propertyNames = propertyNames.Distinct().ToList();

        var dataTable = await data.ToDataTableAsync(new DataTableOptions
        {
            PropertyNames = propertyNames,
            ValueConverters = _table.ValueConverters,
            AddIndexNumberColumn = returnDbGeneratedId,
            Discriminator = _table.Discriminator
        }, cancellationToken);
        var sqlCreateTemptable = dataTable.GenerateTableDefinition(tempTableName, null, _table.ColumnTypeMappings);
        if (_options.CreateIndexOnTempTable)
        {
            sqlCreateTemptable += $"\n{CreateIndex(tempTableName)}";
        }


        var mergeStatementBuilder = new StringBuilder();

        var joinCondition = CreateJoinCondition(dataTable);

        var hint = _options.WithHoldLock ? " WITH (HOLDLOCK)" : string.Empty;

        mergeStatementBuilder.AppendLine($"MERGE {_table.SchemaQualifiedTableName}{hint} t");
        mergeStatementBuilder.AppendLine($"    USING {tempTableName} s");
        mergeStatementBuilder.AppendLine($"ON ({joinCondition})");

        if (_updateColumnNames.Any())
        {
            mergeStatementBuilder.AppendLine($"WHEN MATCHED");
            mergeStatementBuilder.AppendLine($"    THEN UPDATE SET");
            mergeStatementBuilder.AppendLine(string.Join("," + Environment.NewLine, _updateColumnNames.Select(x => "         " + CreateSetStatement(x, "t", "s"))));
        }

        if (_insertColumnNames.Any())
        {
            mergeStatementBuilder.AppendLine($"WHEN NOT MATCHED BY TARGET");
            mergeStatementBuilder.AppendLine($"    THEN INSERT ({_table.CreateDbColumnNames(_insertColumnNames, includeDiscriminator: true)})");
            mergeStatementBuilder.AppendLine($"         VALUES ({_table.CreateColumnNames(_insertColumnNames, "s", includeDiscriminator: true)})");
        }

        if (!string.IsNullOrEmpty(whenNotMatchedBySourceClause))
        {
            mergeStatementBuilder.Append(whenNotMatchedBySourceClause);
        }

        if (returnDbGeneratedId)
        {
            mergeStatementBuilder.AppendLine($"OUTPUT $action, inserted.[{_table.GetDbColumnName(_outputIdColumn)}], s.[{Constants.AutoGeneratedIndexNumberColumn}]");
        }
        else
        {
            mergeStatementBuilder.AppendLine($"OUTPUT $action");
        }

        mergeStatementBuilder.AppendLine(";");

        await _connectionContext.EnsureOpenAsync(cancellationToken);

        Log($"Begin creating temp table:{Environment.NewLine}{sqlCreateTemptable}");
        using (var createTemptableCommand = _connectionContext.CreateTextCommand(sqlCreateTemptable, _options))
        {
            await createTemptableCommand.ExecuteNonQueryAsync(cancellationToken);
        }
        Log("End creating temp table.");

        Log($"Begin executing SqlBulkCopy. TableName: {tempTableName}");
        await _connectionContext.SqlBulkCopyAsync(dataTable, tempTableName, null, _options, cancellationToken);
        Log("End executing SqlBulkCopy.");

        var sqlMergeStatement = mergeStatementBuilder.ToString();

        Log($"Begin merging temp table:{Environment.NewLine}{sqlMergeStatement}");

        BulkMergeResult result = new();
        Dictionary<long, object> returnedIds = null;
        string outputIdDbColumnName = null;

        if (returnDbGeneratedId)
        {
            returnedIds = new Dictionary<long, object>();
            outputIdDbColumnName = _table.GetDbColumnName(_outputIdColumn);
        }

        using (var updateCommand = _connectionContext.CreateTextCommand(sqlMergeStatement, _options))
        {
            var actionParameters = whenNotMatchedBySourceAction?.Parameters.ToSqlParameterInfors() ?? [];
            foreach (var param in actionParameters)
            {
                updateCommand.Parameters.Add(param.Parameter);
            }
            LogParameters(actionParameters);

            using var reader = await updateCommand.ExecuteReaderAsync(cancellationToken);

            while (await reader.ReadAsync(cancellationToken))
            {
                var action = reader["$action"] as string;

                if (action == "INSERT")
                {
                    if (returnDbGeneratedId)
                    {
                        returnedIds[(reader[Constants.AutoGeneratedIndexNumberColumn] as long?).Value] = reader[outputIdDbColumnName];
                    }

                    result.InsertedRows++;
                }
                else if (action == "UPDATE")
                {
                    result.UpdatedRows++;
                }

                result.AffectedRows++;
            }
        }

        Log("End merging temp table.");

        if (returnDbGeneratedId)
        {
            var idProperty = GetIdProperty();

            long idx = 0;
            foreach (var row in data)
            {
                if (returnedIds.TryGetValue(idx, out object id))
                {
                    idProperty.SetValue(row, id);
                }

                idx++;
            }
        }

        return result;
    }

    public async Task<BulkMergeResult> SingleMergeAsync(T data, CancellationToken cancellationToken = default)
    {
        var (whenNotMatchedBySourceClause, whenNotMatchedBySourceAction) = CreateWhenNotMatchedBySourceClause();

        if (!_updateColumnNames.Any() && !_insertColumnNames.Any() && string.IsNullOrEmpty(whenNotMatchedBySourceClause))
        {
            return new BulkMergeResult();
        }

        bool returnDbGeneratedId = _options.ReturnDbGeneratedId && !string.IsNullOrEmpty(_outputIdColumn) && _insertColumnNames.Any();

        var propertyNames = _updateColumnNames.ToList();
        propertyNames.AddRange(_mergeKeys);
        propertyNames.AddRange(_insertColumnNames);
        propertyNames = propertyNames.Distinct().ToList();

        var mergeStatementBuilder = new StringBuilder();

        var joinCondition = CreateJoinCondition();

        var parameterNames = _table.CreateParameterNames(propertyNames, includeDiscriminator: true);
        var columnNames = _table.CreateColumnNames(propertyNames, includeDiscriminator: true);

        var hint = _options.WithHoldLock ? " WITH (HOLDLOCK)" : string.Empty;

        mergeStatementBuilder.AppendLine($"MERGE {_table.SchemaQualifiedTableName}{hint} t");
        mergeStatementBuilder.AppendLine($"    USING (values ({parameterNames})) s({columnNames}) ");
        mergeStatementBuilder.AppendLine($"ON ({joinCondition})");

        if (_updateColumnNames.Any())
        {
            mergeStatementBuilder.AppendLine($"WHEN MATCHED");
            mergeStatementBuilder.AppendLine($"    THEN UPDATE SET");
            mergeStatementBuilder.AppendLine(string.Join("," + Environment.NewLine, _updateColumnNames.Select(x => "         " + CreateSetStatement(x, "t", "s"))));
        }

        if (_insertColumnNames.Any())
        {
            mergeStatementBuilder.AppendLine($"WHEN NOT MATCHED BY TARGET");
            mergeStatementBuilder.AppendLine($"    THEN INSERT ({_table.CreateDbColumnNames(_insertColumnNames, includeDiscriminator: true)})");
            mergeStatementBuilder.AppendLine($"         VALUES ({_table.CreateColumnNames(_insertColumnNames, "s", includeDiscriminator: true)})");
        }

        if (!string.IsNullOrEmpty(whenNotMatchedBySourceClause))
        {
            mergeStatementBuilder.Append(whenNotMatchedBySourceClause);
        }

        if (returnDbGeneratedId)
        {
            mergeStatementBuilder.AppendLine($"OUTPUT $action, inserted.[{_table.GetDbColumnName(_outputIdColumn)}]");
        }
        else
        {
            mergeStatementBuilder.AppendLine($"OUTPUT $action");
        }

        mergeStatementBuilder.AppendLine(";");

        await _connectionContext.EnsureOpenAsync(cancellationToken);

        var sqlMergeStatement = mergeStatementBuilder.ToString();

        Log($"Begin merging temp table:{Environment.NewLine}{sqlMergeStatement}");

        BulkMergeResult result = new();
        string outputIdDbColumnName = null;

        if (returnDbGeneratedId)
        {
            outputIdDbColumnName = _table.GetDbColumnName(_outputIdColumn);
        }

        using (var updateCommand = _connectionContext.CreateTextCommand(sqlMergeStatement, _options))
        {
            LogParameters(_table.CreateSqlParameters(updateCommand, data, propertyNames, includeDiscriminator: true, autoAdd: true));

            var actionParameters = whenNotMatchedBySourceAction?.Parameters.ToSqlParameterInfors() ?? [];
            foreach (var param in actionParameters)
            {
                updateCommand.Parameters.Add(param.Parameter);
            }
            LogParameters(actionParameters);

            using var reader = await updateCommand.ExecuteReaderAsync(cancellationToken);

            while (await reader.ReadAsync(cancellationToken))
            {
                var action = reader["$action"] as string;

                if (action == "INSERT")
                {
                    if (returnDbGeneratedId)
                    {
                        var idProperty = GetIdProperty();
                        idProperty.SetValue(data, reader[outputIdDbColumnName]);
                    }

                    result.InsertedRows++;
                }
                else if (action == "UPDATE")
                {
                    result.UpdatedRows++;
                }

                result.AffectedRows++;
            }
        }

        Log("End merging temp table.");

        return result;
    }
}
