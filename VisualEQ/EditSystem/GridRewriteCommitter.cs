using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Dapper;
using VisualEQ.Database.Models;

namespace VisualEQ.EditSystem
{
    // Writes the GridRewrites of a buffer. The grid tables are MyISAM, which knows no transactions, so
    // a rollback can't bring a grid back. Instead the old rows go to an undo file before anything is
    // changed, and the same statements put them back when the commit fails halfway.
    public static class GridRewriteCommitter
    {
        public static readonly string UndoFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VisualEQ", "undo");

        public sealed class Undo
        {
            public string File;
            public List<string> Statements = new List<string>();
        }

        sealed class Row
        {
            public int Number { get; set; }
            public double X { get; set; }
            public double Y { get; set; }
            public double Z { get; set; }
            public double Heading { get; set; }
            public int Pause { get; set; }
            public int Centerpoint { get; set; }
        }

        // Checks that the database still has the waypoints the rewrites were based on, and saves them
        // to the undo file. Throws, with nothing changed, when it doesn't or the file can't be written.
        public static async Task<Undo> PrepareAsync(IDbConnection db, string zone, IEnumerable<GridRewrite> rewrites, string folder = null)
        {
            var undo = new Undo();
            var text = new StringBuilder();
            var ids = new List<int>();
            foreach (var r in rewrites)
            {
                var key = new { r.GridId, r.ZoneId };
                var type = await db.QueryFirstOrDefaultAsync<int?>("SELECT type FROM grid WHERE id = @GridId AND zoneid = @ZoneId", key);
                // "+ 0e0": a plain FLOAT column is sent rounded to six digits.
                var rows = (await db.QueryAsync<Row>(@"
                    SELECT number, x + 0e0 AS X, y + 0e0 AS Y, z + 0e0 AS Z, heading + 0e0 AS Heading, pause, centerpoint
                    FROM grid_entries WHERE gridid = @GridId AND zoneid = @ZoneId ORDER BY number", key)).ToList();

                var old = r.Original.OrderBy(w => w.Number).ToList();
                if (type != r.OriginalType || rows.Count != old.Count || rows.Zip(old, (a, b) => Same(ToEntry(a), b)).Contains(false))
                    throw new InvalidOperationException(
                        $"Grid {r.GridId} was changed in the database after you loaded the zone. Nothing was saved. " +
                        "Revert its cleaning, load the zone again and clean it anew.");

                ids.Add(r.GridId);
                text.AppendLine($"-- Grid {r.GridId}: {rows.Count} waypoints before, {r.Current.Count} after.");
                void Add(string sql) { undo.Statements.Add(sql); text.AppendLine(sql + ";"); }
                Add($"DELETE FROM grid_entries WHERE gridid = {r.GridId} AND zoneid = {r.ZoneId}");
                if (rows.Count > 0)
                    Add("INSERT INTO grid_entries (gridid, zoneid, number, x, y, z, heading, pause, centerpoint) VALUES\n" +
                        string.Join(",\n", rows.Select(w => Values(r, w.Number, w.X, w.Y, w.Z, w.Heading, w.Pause, w.Centerpoint))));
                Add($"UPDATE grid SET type = {type} WHERE id = {r.GridId} AND zoneid = {r.ZoneId}");
            }

            if (folder == null) folder = UndoFolder;
            Directory.CreateDirectory(folder);
            var now = DateTime.Now;
            var name = $"{now:yyyy-MM-dd_HHmmss}_{zone}_grid{(ids.Count == 1 ? $"_{ids[0]}" : $"s_{ids.Count}")}.sql";
            undo.File = Path.Combine(folder, name);
            using (var file = new StreamWriter(new FileStream(undo.File, FileMode.CreateNew)))
                file.Write($"-- VisualEQ, {now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}. Puts back the path grids of {zone} that were cleaned then.\n" +
                           "-- Run it on the world database, then #repop the zone.\n" + text);
            return undo;
        }

        public static async Task<int> WriteAsync(IDbConnection db, IDbTransaction tx, IEnumerable<GridRewrite> rewrites)
        {
            var written = 0;
            foreach (var r in rewrites)
            {
                if (r.Current.Count == 0) throw new InvalidOperationException($"Grid {r.GridId} would lose all its waypoints.");
                var key = new { r.GridId, r.ZoneId, Type = r.CurrentType, Numbers = r.Current.Select(w => w.Number) };
                // The new rows first: the grid is never empty, not even for a moment.
                await db.ExecuteAsync("REPLACE INTO grid_entries (gridid, zoneid, number, x, y, z, heading, pause, centerpoint) VALUES\n" +
                    string.Join(",\n", r.Current.Select(w => Values(r, w.Number, w.X, w.Y, w.Z, w.Heading, w.Pause, w.Centerpoint))), null, tx);
                await db.ExecuteAsync("DELETE FROM grid_entries WHERE gridid = @GridId AND zoneid = @ZoneId AND number NOT IN @Numbers", key, tx);
                await db.ExecuteAsync("UPDATE grid SET type = @Type WHERE id = @GridId AND zoneid = @ZoneId", key, tx);
                written++;
            }
            return written;
        }

        public static async Task RestoreAsync(IDbConnection db, Undo undo)
        {
            foreach (var sql in undo.Statements) await db.ExecuteAsync(sql);
        }

        internal static bool Same(GridEntry a, GridEntry b)
        {
            bool Near(float p, float q) => Math.Abs(p - q) <= 0.01f + Math.Abs(q) * 1e-5f;
            // Centerpoint isn't compared: waypoints loaded through a spawn come without it.
            return a.Number == b.Number && Near(a.X, b.X) && Near(a.Y, b.Y) && Near(a.Z, b.Z) &&
                   Near(a.Heading, b.Heading) && a.Pause == b.Pause;
        }

        static GridEntry ToEntry(Row w) => new GridEntry
        {
            Number = w.Number, X = (float)w.X, Y = (float)w.Y, Z = (float)w.Z, Heading = (float)w.Heading, Pause = w.Pause,
        };

        static string Values(GridRewrite r, int number, double x, double y, double z, double heading, int pause, int centerpoint) =>
            string.Format(CultureInfo.InvariantCulture, "({0}, {1}, {2}, {3:R}, {4:R}, {5:R}, {6:R}, {7}, {8})",
                r.GridId, r.ZoneId, number, x, y, z, heading, pause, centerpoint);
    }
}
