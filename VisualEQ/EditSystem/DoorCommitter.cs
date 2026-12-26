using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Dapper;
using VisualEQ.Database.Constants;
using VisualEQ.Database.Models;

namespace VisualEQ.EditSystem
{
    // Writes the changed doors. Like the grid tables, `doors` is MyISAM and knows no transactions, so the
    // way back goes to an undo file first; see GridRewriteCommitter.
    public static class DoorCommitter
    {
        // Checks that nobody else changed these rows, and writes the undo file. Throws, with nothing
        // changed, when someone did or the file can't be written.
        public static async Task<GridRewriteCommitter.Undo> PrepareAsync(IDbConnection db, string zone, ICollection<DoorEdit> edits, string folder = null)
        {
            var old = edits.Where(e => e.Original != null).ToList();
            var rows = old.Count == 0 ? new Dictionary<int, Door>()
                : (await db.QueryAsync<Door>(SqlQueries.GetDoorsById, new { Ids = old.Select(e => e.Original.Id) })).ToDictionary(d => d.Id);
            foreach (var edit in old)
                if (!rows.TryGetValue(edit.Original.Id, out var row) || Door.Differences(row, edit.Original).Any())
                    throw new InvalidOperationException(
                        $"Door {edit.Original.DoorId} was changed in the database after you loaded the zone. Nothing was saved. " +
                        "Take its change back, load the zone again and redo it.");

            foreach (var row in edits.Where(e => e.Current != null && e.Current.DoorId != e.Original?.DoorId).Select(e => e.Current))
            {
                var holder = await db.QueryFirstOrDefaultAsync<int?>(
                    "SELECT id FROM doors WHERE zone = @Zone AND doorid = @DoorId AND version = @Version", row);
                if (holder != null && !edits.Any(e => e.Original?.Id == holder && e.Current == null))
                    throw new InvalidOperationException(
                        $"Someone else added a door {row.DoorId} after you loaded the zone. Nothing was saved. Load the zone again and redo yours.");
            }

            // The other way around as WriteAsync: first the new doors go, last the deleted ones come back.
            var undo = new GridRewriteCommitter.Undo();
            foreach (var row in edits.Where(e => e.Original == null).Select(e => e.Current))
                undo.Statements.Add($"DELETE FROM doors WHERE zone = {Sql(row.Zone)} AND doorid = {row.DoorId} AND version = {row.Version} AND name = {Sql(row.Name)}");
            foreach (var edit in old.Where(e => e.Current != null)) undo.Statements.Add(Update(edit.Current, edit.Original));
            foreach (var edit in old.Where(e => e.Current == null)) undo.Statements.Add(Insert(edit.Original, withId: true));

            if (folder == null) folder = GridRewriteCommitter.UndoFolder;
            Directory.CreateDirectory(folder);
            var now = DateTime.Now;
            undo.File = Path.Combine(folder, $"{now:yyyy-MM-dd_HHmmss}_{zone}_doors_{edits.Count}.sql");
            using (var file = new StreamWriter(new FileStream(undo.File, FileMode.CreateNew), new UTF8Encoding(false)))
            {
                file.Write($"-- VisualEQ, {now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}. Puts back the doors of {zone} that were changed then.\n" +
                           "-- Run it on the world database, then '#reload static' in the zone.\n");
                foreach (var sql in undo.Statements) file.Write(sql + ";\n");
            }
            return undo;
        }

        // Returns the database's ids of the new doors, by the ids they had until now.
        public static async Task<Dictionary<int, int>> WriteAsync(IDbConnection db, IDbTransaction tx, ICollection<DoorEdit> edits)
        {
            var ids = new Dictionary<int, int>();
            foreach (var edit in edits.Where(e => e.Current == null))
                await db.ExecuteAsync("DELETE FROM doors WHERE id = @Id", new { edit.Original.Id }, tx);
            foreach (var edit in edits.Where(e => e.Current != null && e.Original != null))
                await db.ExecuteAsync(Update(edit.Original, edit.Current), null, tx);
            foreach (var row in edits.Where(e => e.Original == null).Select(e => e.Current))
                ids[row.Id] = await db.ExecuteScalarAsync<int>(Insert(row, withId: false) + "; SELECT LAST_INSERT_ID()", null, tx);
            return ids;
        }

        // Only the columns that differ.
        static string Update(Door from, Door to) =>
            $"UPDATE doors SET {string.Join(", ", Door.Differences(from, to).Select(c => $"{c.Name} = {Sql(c.Get(to))}"))} WHERE id = {to.Id}";

        // A deleted row comes back with its id. IGNORE, because after a failure it may never have gone.
        static string Insert(Door row, bool withId) =>
            $"INSERT {(withId ? "IGNORE " : "")}INTO doors ({(withId ? "id, " : "")}{string.Join(", ", Door.Columns.Select(c => c.Name))}) " +
            $"VALUES ({(withId ? $"{row.Id}, " : "")}{string.Join(", ", Door.Columns.Select(c => Sql(c.Get(row))))})";

        static string Sql(object value)
        {
            switch (value)
            {
                case null: return "NULL";
                case string text: return "'" + text.Replace("\\", "\\\\").Replace("'", "''") + "'";
                case float number: return number.ToString("R", CultureInfo.InvariantCulture);
                default: return Convert.ToString(value, CultureInfo.InvariantCulture);
            }
        }
    }
}
