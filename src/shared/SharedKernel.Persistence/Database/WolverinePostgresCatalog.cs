using System.Data.Common;

namespace SharedKernel.Persistence.Database;

/// <summary>Recognizes only the ID-only 6.64.0 store and its frozen 7.1.1 expansion.</summary>
internal static class WolverinePostgresCatalog
{
    internal const string MarkerPrefix = "teck.cloud.messaging-schema:";

    /// <summary>Ignores physical column numbers, live sequence values and generated NOT NULL names.</summary>
    private const string Catalog =
        "WITH objects AS ( " +
        "    SELECT c.* FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @schema " +
        ") " +
        "SELECT 'schema' FROM pg_namespace WHERE nspname = @schema " +
        "UNION ALL " +
        "SELECT 'table ' || c.relname || ': ' || string_agg( " +
        "    a.attname || ' ' || format_type(a.atttypid, a.atttypmod) " +
        "    || CASE WHEN a.attnotnull THEN '!' ELSE '' END " +
        "    || coalesce('=' || replace(pg_get_expr(d.adbin, d.adrelid), quote_ident(@schema) || '.', ''), ''), " +
        "    ', ' ORDER BY a.attnum) " +
        "FROM objects c JOIN pg_attribute a ON a.attrelid = c.oid " +
        "LEFT JOIN pg_attrdef d ON d.adrelid = c.oid AND d.adnum = a.attnum " +
        "WHERE c.relkind = 'r' AND a.attnum > 0 AND NOT a.attisdropped " +
        "GROUP BY c.oid, c.relname " +
        "UNION ALL " +
        "SELECT 'constraint ' || c.relname || ' ' || k.conname || ' ' || " +
        "    replace(pg_get_constraintdef(k.oid), quote_ident(@schema) || '.', '') " +
        "FROM objects c JOIN pg_constraint k ON k.conrelid = c.oid WHERE k.contype <> 'n' " +
        "UNION ALL " +
        "SELECT replace(pg_get_indexdef(c.oid), quote_ident(@schema) || '.', '') " +
        "FROM objects c JOIN pg_index i ON i.indexrelid = c.oid " +
        "WHERE i.indisvalid AND i.indisready AND i.indislive " +
        "UNION ALL " +
        "SELECT 'serial ' || c.relname || ' ' || t.relname || '.' || a.attname " +
        "FROM objects c JOIN pg_sequence s ON s.seqrelid = c.oid " +
        "JOIN pg_depend d ON d.objid = c.oid AND d.classid = 'pg_class'::regclass AND d.deptype = 'a' " +
        "JOIN objects t ON t.oid = d.refobjid JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = d.refobjsubid " +
        "WHERE s.seqtypid = 'integer'::regtype AND s.seqstart = 1 AND s.seqincrement = 1 AND s.seqmin = 1 " +
        "  AND s.seqmax = 2147483647 AND s.seqcache = 1 AND NOT s.seqcycle " +
        "UNION ALL " +
        "SELECT 'unexpected object' FROM objects c WHERE c.relkind NOT IN ('r','i','S') OR c.relpersistence <> 'p' " +
        "  OR c.relispartition OR c.relrowsecurity OR c.relhasrules " +
        "  OR (c.relkind = 'r' AND c.relnatts = 0) " +
        "  OR EXISTS (SELECT FROM pg_trigger t WHERE t.tgrelid = c.oid AND NOT t.tgisinternal) " +
        "  OR EXISTS (SELECT FROM pg_inherits h WHERE h.inhrelid = c.oid OR h.inhparent = c.oid) " +
        "  OR EXISTS (SELECT FROM pg_attribute a JOIN pg_type t ON t.oid = a.atttypid " +
        "             WHERE a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped " +
        "               AND (a.attidentity <> '' OR a.attgenerated <> '' OR a.attcollation <> t.typcollation)) " +
        "UNION ALL " +
        "SELECT 'unexpected dependency' FROM pg_depend d JOIN pg_namespace n ON n.oid = d.refobjid " +
        "WHERE n.nspname = @schema AND d.refclassid = 'pg_namespace'::regclass AND d.classid <> 'pg_class'::regclass " +
        "UNION ALL " +
        "SELECT 'relations ' || count(*) FROM objects HAVING count(*) > 0 " +
        "UNION ALL " +
        "SELECT 'marker ' || n.nspname || ' ' || c.relname || ' ' || a.attname || ' ' || d.description " +
        "FROM pg_description d JOIN pg_class c ON c.oid = d.objoid JOIN pg_namespace n ON n.oid = c.relnamespace " +
        "JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum = d.objsubid " +
        "WHERE d.classoid = 'pg_class'::regclass AND (starts_with(d.description, '" + MarkerPrefix + "') " +
        "   OR (n.nspname = @schema AND c.relname = 'wolverine_incoming_envelopes' AND a.attname = 'group_id')) " +
        "UNION ALL " +
        "SELECT 'not a writable primary' WHERE pg_is_in_recovery() OR current_setting('transaction_read_only') = 'on'";

    private const string Incoming = "table wolverine_incoming_envelopes: id uuid!, status character varying!, owner_id integer!, execution_time timestamp with time zone, attempts integer=0, body bytea!, message_type character varying!, received_at character varying, keep_until timestamp with time zone";
    private const string DeadLetters = "table wolverine_dead_letters: id uuid!, execution_time timestamp with time zone, body bytea!, message_type character varying!, received_at character varying, source character varying, exception_type character varying, exception_message character varying, sent_at timestamp with time zone, replayable boolean, failure_group character varying(100), failure_title character varying(500), failed_at timestamp with time zone, first_failed_at timestamp with time zone, replay_count integer, last_replayed_at timestamp with time zone, archived_at timestamp with time zone";

    private static readonly string[] Common =
    [
        "schema",
        "table wolverine_agent_restrictions: id uuid!, uri character varying!, type character varying!, node integer!=0",
        "table wolverine_control_queue: id uuid!, message_type character varying!, node_id uuid!, body bytea!, posted timestamp with time zone!=now(), expires timestamp with time zone",
        "table wolverine_dead_letter_history: id uuid!, replay_count integer, last_replayed_at timestamp with time zone, first_failed_at timestamp with time zone",
        "table wolverine_node_assignments: id character varying!, node_id uuid, started timestamp with time zone!=now()",
        "table wolverine_node_records: id integer!=nextval('wolverine_node_records_id_seq'::regclass), node_number integer!, event_name character varying!, timestamp timestamp with time zone!=now(), description character varying",
        "table wolverine_nodes: id uuid!, node_number integer!=nextval('wolverine_nodes_node_number_seq'::regclass), description character varying!, uri character varying!, started timestamp with time zone!=now(), health_check timestamp with time zone!=now(), version character varying, capabilities text[]",
        "table wolverine_outgoing_envelopes: id uuid!, owner_id integer!, destination character varying!, deliver_by timestamp with time zone, body bytea!, attempts integer=0, message_type character varying!",
        "serial wolverine_node_records_id_seq wolverine_node_records.id",
        "serial wolverine_nodes_node_number_seq wolverine_nodes.node_number",
        "constraint wolverine_node_assignments fkey_wolverine_node_assignments_node_id FOREIGN KEY (node_id) REFERENCES wolverine_nodes(id) ON DELETE CASCADE",
        "CREATE INDEX idx_wolverine_dead_letter_history_last_replayed_at ON wolverine_dead_letter_history USING btree (last_replayed_at)",
        "CREATE INDEX idx_wolverine_dead_letters_failure_group ON wolverine_dead_letters USING btree (failure_group)",
        "CREATE INDEX idx_wolverine_dead_letters_replayable ON wolverine_dead_letters USING btree (replayable) WHERE (replayable = true)",
        "CREATE INDEX idx_wolverine_incoming_envelopes_keep_until ON wolverine_incoming_envelopes USING btree (keep_until) WHERE ((status)::text = 'Handled'::text)",
        "CREATE INDEX idx_wolverine_incoming_envelopes_owner ON wolverine_incoming_envelopes USING btree (owner_id) WHERE (owner_id <> 0)",
        "CREATE INDEX idx_wolverine_incoming_envelopes_recover ON wolverine_incoming_envelopes USING btree (received_at) WHERE (((status)::text = 'Incoming'::text) AND (owner_id = 0))",
        "CREATE INDEX idx_wolverine_incoming_envelopes_scheduled ON wolverine_incoming_envelopes USING btree (execution_time) WHERE ((status)::text = 'Scheduled'::text)",
        "CREATE INDEX idx_wolverine_outgoing_envelopes_owner ON wolverine_outgoing_envelopes USING btree (owner_id) WHERE (owner_id <> 0)",
        "CREATE INDEX idx_wolverine_outgoing_envelopes_recover ON wolverine_outgoing_envelopes USING btree (destination) WHERE (owner_id = 0)",
    ];

    internal enum State
    {
        Absent = 0,
        Prior = 1,
        Current = 2,
    }

    internal static async Task<State> ValidateAsync(DbCommand command, string schema, string marker, bool applied, CancellationToken cancellationToken)
    {
        command.CommandText = Catalog;
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var lifetime = reader.ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && !applied)
        {
            return State.Absent;
        }

        var expected = Expected(schema, marker, applied);
        if (reader.HasRows)
        {
            do
            {
                if (!expected.Remove(reader.GetString(0)))
                {
                    throw new InvalidOperationException("Unexpected messaging catalog object or schema binding.");
                }
            }
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false));
        }

        var recognized = applied ? State.Current : State.Prior;
        return expected.Count == 0
            ? recognized
            : throw new InvalidOperationException("Incomplete messaging catalog or schema binding: missing " + expected.First());
    }

    private static HashSet<string> Expected(string schema, string marker, bool applied)
    {
        var rows = new HashSet<string>(Common, StringComparer.Ordinal);
        foreach (var table in new[] { "agent_restrictions", "control_queue", "dead_letter_history", "dead_letters", "incoming_envelopes", "node_assignments", "node_records", "nodes", "outgoing_envelopes" })
        {
            _ = rows.Add($"constraint wolverine_{table} pkey_wolverine_{table}_id PRIMARY KEY (id)");
            _ = rows.Add($"CREATE UNIQUE INDEX pkey_wolverine_{table}_id ON wolverine_{table} USING btree (id)");
        }

        if (applied)
        {
            _ = rows.Add("relations 32");
            _ = rows.Add(Incoming + ", group_id character varying");
            _ = rows.Add(DeadLetters + ", saga_id character varying(500), tag character varying(100)");
            _ = rows.Add("CREATE INDEX idx_wolverine_incoming_envelopes_group_id ON wolverine_incoming_envelopes USING btree (group_id) WHERE ((status)::text = 'Scheduled'::text)");
            _ = rows.Add("CREATE INDEX idx_wolverine_dead_letters_saga_id ON wolverine_dead_letters USING btree (saga_id)");
            _ = rows.Add("CREATE INDEX idx_wolverine_dead_letters_tag ON wolverine_dead_letters USING btree (tag)");
            _ = rows.Add($"marker {schema} wolverine_incoming_envelopes group_id {marker}");
        }
        else
        {
            _ = rows.Add("relations 29");
            _ = rows.Add(Incoming);
            _ = rows.Add(DeadLetters);
        }

        return rows;
    }
}
