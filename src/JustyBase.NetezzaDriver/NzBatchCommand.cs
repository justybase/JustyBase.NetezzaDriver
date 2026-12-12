using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace JustyBase.NetezzaDriver;

/// <summary>
/// One statement of an <see cref="NzBatch"/>, with its own parameters.
/// Parameters bind exactly like <see cref="NzCommand"/> parameters: as
/// escaped SQL literals rendered on the client before execution.
/// </summary>
public sealed class NzBatchCommand : DbBatchCommand
{
    private readonly NzParameterCollection _parameters = [];
    private string _commandText = string.Empty;
    private CommandType _commandType = CommandType.Text;
    private int _recordsAffected = -1;

    /// <summary>Creates an empty batch command.</summary>
    public NzBatchCommand()
    {
    }

    /// <summary>Creates a batch command with the given SQL text.</summary>
    public NzBatchCommand(string commandText)
    {
        _commandText = commandText ?? string.Empty;
    }

    /// <inheritdoc/>
    [AllowNull]
    public override string CommandText
    {
        get => _commandText;
        set => _commandText = value ?? string.Empty;
    }

    /// <inheritdoc/>
    public override CommandType CommandType
    {
        get => _commandType;
        set
        {
            if (value != CommandType.Text)
                throw new NotSupportedException("Only CommandType.Text is supported.");
            _commandType = value;
        }
    }

    /// <summary>
    /// Affected-row count of this command's statement after
    /// <see cref="NzBatch.ExecuteNonQuery"/>/<see cref="NzBatch.ExecuteScalar"/>,
    /// or -1 when the statement carries no count (SELECT or DDL), after an
    /// error, and after <see cref="DbBatch.ExecuteReader(System.Data.CommandBehavior)"/>.
    /// </summary>
    public override int RecordsAffected => _recordsAffected;

    internal void SetRecordsAffected(int value) => _recordsAffected = value;

    /// <inheritdoc/>
    protected override DbParameterCollection DbParameterCollection => _parameters;

    /// <summary>Gets the parameters of this command as its concrete type.</summary>
    public new NzParameterCollection Parameters => _parameters;

    /// <inheritdoc/>
    public override DbParameter CreateParameter() => new NzParameter();

    internal string RenderSql()
    {
        if (string.IsNullOrWhiteSpace(_commandText))
            throw new InvalidOperationException("A batch command has an empty CommandText.");

        if (_parameters.Count == 0)
        {
            var plan = NzParameterHelper.ParseTemplate(_commandText);
            if (plan.Placeholders.Length > 0)
            {
                var first = plan.Placeholders[0];
                string name = first.IsNamed ? _commandText.Substring(first.Start, first.Length) : "?";
                throw new InvalidOperationException($"Missing value for SQL parameter '{name}'.");
            }

            return _commandText;
        }

        var template = NzParameterHelper.ParseTemplate(_commandText);
        return NzParameterHelper.RenderWithPlan(_commandText, template, _parameters);
    }
}
