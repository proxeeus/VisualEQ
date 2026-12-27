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
    // Writes the areas NPCs wander in. `spawngroup` is MyISAM and knows no transactions, so the way back
    // goes to an undo file first; see GridRewriteCommitter.
    public static class AreaCommitter
    {
        // Checks that nobody else changed these areas, and writes the undo file. Throws, with nothing
        // changed, when someone did or the file can't be written.
        public static async Task<GridRewriteCommitter.Undo> PrepareAsync(IDbConnection db, string zone, ICollection<AreaEdit> edits, string folder = null)
        {
            var rows = (await db.QueryAsync<WanderArea>(SqlQueries.GetWanderAreasById, new { Ids = edits.Select(e => e.Original.GroupId) }))
                .ToDictionary(a => a.GroupId);
            foreach (var edit in edits)
                if (!rows.TryGetValue(edit.Original.GroupId, out var row) || WanderArea.Differences(row, edit.Original).Any())
                    throw new InvalidOperationException(
                        $"The area of {edit.DisplayName} was changed in the database after you loaded the zone. Nothing was saved. " +
                        "Take its change back, load the zone again and redo it.");

            var undo = new GridRewriteCommitter.Undo();
            foreach (var edit in edits) undo.Statements.Add(Update(edit.Current, edit.Original, edit.Original.GroupId));

            if (folder == null) folder = GridRewriteCommitter.UndoFolder;
            Directory.CreateDirectory(folder);
            var now = DateTime.Now;
            undo.File = Path.Combine(folder, $"{now:yyyy-MM-dd_HHmmss}_{zone}_areas_{edits.Count}.sql");
            using (var file = new StreamWriter(new FileStream(undo.File, FileMode.CreateNew), new UTF8Encoding(false)))
            {
                file.Write($"-- VisualEQ, {now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}. Puts back the areas NPCs of {zone} wandered in before.\n" +
                           "-- Run it on the world database, then #repop the zone.\n");
                foreach (var sql in undo.Statements) file.Write(sql + ";\n");
            }
            return undo;
        }

        public static async Task WriteAsync(IDbConnection db, IDbTransaction tx, IEnumerable<AreaEdit> edits)
        {
            foreach (var edit in edits) await db.ExecuteAsync(Update(edit.Original, edit.Current, edit.Original.GroupId), null, tx);
        }

        // For the group of a new spawn, which has the defaults of the table.
        public static async Task WriteNewAsync(IDbConnection db, IDbTransaction tx, int groupId, WanderArea area) =>
            await db.ExecuteAsync(Update(WanderArea.Columns, area, groupId), null, tx);

        // Only the columns that differ.
        static string Update(WanderArea from, WanderArea to, int groupId) => Update(WanderArea.Differences(from, to), to, groupId);

        static string Update(IEnumerable<WanderArea.Column> columns, WanderArea to, int groupId) =>
            $"UPDATE spawngroup SET {string.Join(", ", columns.Select(c => $"{c.Name} = {Sql(c.Get(to))}"))} WHERE id = {groupId}";

        static string Sql(object value) => value is float number
            ? number.ToString("R", CultureInfo.InvariantCulture)
            : Convert.ToString(value, CultureInfo.InvariantCulture);
    }
}
