using System.Numerics;
using VisualEQ.Database.Models;

namespace VisualEQ.ZonePointSystem
{
    // Editor-side wrapper around one TrilogyZonePoint row. Same shape as SpawnPoint:
    // Original* fields captured at load and after every save, Current* fields mutated by
    // edits, IsDirty flag for the marker/sidebar UI. Revert() restores originals.
    //
    // Coordinates: the Row holds DB-space (X = east/west, Y = north/south, Z = up).
    // SceneCenter / SceneTarget expose scene-space (X/Y swapped) for renderer + hit-test.
    public class ZonePoint
    {
        public TrilogyZonePoint Row { get; }

        // Baseline captured at load and after a save — used by Revert and by undo/commit to know when a
        // Current* value has drifted back to the original (drop the buffer entry).
        public float OriginalX { get; private set; }
        public float OriginalY { get; private set; }
        public float OriginalZ { get; private set; }
        public int OriginalZrange { get; private set; }
        public int OriginalMaxZDiff { get; private set; }

        // v3 scalar-field baselines — captured at the same moments so the inspector's per-field
        // actions have a stable revert target and the buffer's "clean now, drop it" check
        // has a comparison value.
        public float OriginalHeading { get; private set; }
        public string OriginalTargetZone { get; private set; }
        public float OriginalTargetX { get; private set; }
        public float OriginalTargetY { get; private set; }
        public float OriginalTargetZ { get; private set; }
        public byte OriginalUseNewZoning { get; private set; }
        public float OriginalMinVert { get; private set; }
        public float OriginalMaxVert { get; private set; }
        public float OriginalCenterPoint { get; private set; }
        public int OriginalKeepX { get; private set; }
        public int OriginalKeepY { get; private set; }
        public int OriginalKeepZ { get; private set; }

        public bool IsDirty { get; private set; }

        // A newly-created row that hasn't been persisted yet (its Row.Id is a negative
        // temp id). Renderers can style it distinctly; commit path INSERTs instead of
        // UPDATEs; undo-insert removes it entirely rather than reverting Row.*.
        public bool IsPendingInsert => Row.Id < 0;

        // Row physically belongs to another zone (its Row.Zone != currently-loaded zone)
        // but lands INSIDE the current zone via target_zone. Rendered as a landing pad +
        // heading arrow at the target coord; inspector limits editable fields to the
        // heading (the direction the arriving player faces).
        public bool IsIncoming { get; internal set; }

        public ZonePoint(TrilogyZonePoint row)
        {
            Row = row;
            MarkSaved();
        }

        // Scene-space center. Wildcarded axes stay at their sentinel value — the renderer
        // decides how to handle them (slab, hide, etc.).
        public Vector3 SceneCenter => new Vector3(Row.Y, Row.X, Row.Z);

        public Vector3 SceneTarget => new Vector3(Row.TargetY, Row.TargetX, Row.TargetZ);

        public bool SameZone => string.Equals(Row.Zone, Row.TargetZone, System.StringComparison.OrdinalIgnoreCase);

        // What the server keeps (CheckTrilogyZoneLines): any axis of a box, only the place along a wall.
        public bool KeepsX => Row.UseNewZoning == 0 ? Row.KeepX == 1 || ZonePointWildcards.IsWildcard(Row.TargetX) : Row.UseNewZoning == 2 && Row.KeepX == 1;
        public bool KeepsY => Row.UseNewZoning == 0 ? Row.KeepY == 1 || ZonePointWildcards.IsWildcard(Row.TargetY) : Row.UseNewZoning == 1 && Row.KeepY == 1;
        public bool KeepsZ => Row.UseNewZoning == 0 && (Row.KeepZ == 1 || ZonePointWildcards.IsWildcard(Row.TargetZ));

        // Where someone lands who takes the line at its own position, in scene space. Not in the middle of
        // MinVert and MaxVert: many walls have numbers of the wrong axis there. Can still have a wildcard.
        public Vector3 SceneLanding => new Vector3(
            KeepsY ? Row.Y : Row.TargetY,
            KeepsX ? Row.X : Row.TargetX,
            KeepsZ ? Row.Z : Row.TargetZ);

        // The landing on screen isn't the one in the database.
        public bool LandingNotSaved => IsPendingInsert || Row.TargetZone != OriginalTargetZone ||
            Row.TargetX != OriginalTargetX || Row.TargetY != OriginalTargetY || Row.TargetZ != OriginalTargetZ ||
            Row.KeepX != OriginalKeepX || Row.KeepY != OriginalKeepY || Row.KeepZ != OriginalKeepZ;

        // The way a player faces after landing, in scene space. The row has half of the server's 0-512;
        // 0 is north, which is +X in the scene.
        public Vector3 SceneFacing => Vector3.Normalize(Vector3.Transform(new Vector3(1, 0, 0),
            SpawnSystem.SpawnManager.HeadingToRotation(Row.Heading * 2f)));

        public bool HasSourceWildcard =>
            ZonePointWildcards.IsWildcard(Row.X) || ZonePointWildcards.IsWildcard(Row.Y);

        public bool HasTargetWildcard =>
            ZonePointWildcards.IsWildcard(Row.TargetX) ||
            ZonePointWildcards.IsWildcard(Row.TargetY) ||
            ZonePointWildcards.IsWildcard(Row.TargetZ);

        // A copy goes next to the box, so the box has to be somewhere. Of a wall one is enough.
        public bool CanDuplicate =>
            !IsIncoming && Row.UseNewZoning == 0 && !HasSourceWildcard && Health != ZonePointHealth.Red;

        // Red trumps Purple trumps Yellow trumps Green. (0,0,0) is dead even if it has a
        // valid target — the row will silently never fire.
        public ZonePointHealth Health
        {
            get
            {
                if (Row.X == 0 && Row.Y == 0 && Row.Z == 0) return ZonePointHealth.Red;
                if (HasSourceWildcard)                       return ZonePointHealth.Purple;
                if (HasTargetWildcard)                       return ZonePointHealth.Yellow;
                return ZonePointHealth.Green;
            }
        }

        // ─── Mutations ────────────────────────────────────────────────────────────────
        // Every mutator flips IsDirty; the buffer/commit layer decides whether the row
        // has actually diverged from its Original* baseline (and drops the entry if not).

        public void MarkMoved(Vector3 sceneCenter)
        {
            Row.X = sceneCenter.Y;
            Row.Y = sceneCenter.X;
            Row.Z = sceneCenter.Z;
            IsDirty = true;
        }

        public void MarkResized(int zrange, int maxZDiff)
        {
            Row.Zrange   = zrange;
            Row.MaxZDiff = maxZDiff;
            IsDirty = true;
        }

        public void SetHeading(float heading)      { Row.Heading = heading; IsDirty = true; }
        public void SetTargetZone(string zone)     { Row.TargetZone = zone; IsDirty = true; }
        public void SetTargetX(float v)            { Row.TargetX = v; IsDirty = true; }
        public void SetTargetY(float v)            { Row.TargetY = v; IsDirty = true; }
        public void SetTargetZ(float v)            { Row.TargetZ = v; IsDirty = true; }
        public void SetUseNewZoning(byte v)        { Row.UseNewZoning = v; IsDirty = true; }
        public void SetMinVert(float v)            { Row.MinVert = v; IsDirty = true; }
        public void SetMaxVert(float v)            { Row.MaxVert = v; IsDirty = true; }
        public void SetCenterPoint(float v)        { Row.CenterPoint = v; IsDirty = true; }
        public void SetKeepX(int v)                { Row.KeepX = v; IsDirty = true; }
        public void SetKeepY(int v)                { Row.KeepY = v; IsDirty = true; }
        public void SetKeepZ(int v)                { Row.KeepZ = v; IsDirty = true; }

        // What is in the row now is in the database: the state Revert() goes back to.
        public void MarkSaved()
        {
            OriginalX            = Row.X;
            OriginalY            = Row.Y;
            OriginalZ            = Row.Z;
            OriginalZrange       = Row.Zrange;
            OriginalMaxZDiff     = Row.MaxZDiff;
            OriginalHeading      = Row.Heading;
            OriginalTargetZone   = Row.TargetZone;
            OriginalTargetX      = Row.TargetX;
            OriginalTargetY      = Row.TargetY;
            OriginalTargetZ      = Row.TargetZ;
            OriginalUseNewZoning = Row.UseNewZoning;
            OriginalMinVert      = Row.MinVert;
            OriginalMaxVert      = Row.MaxVert;
            OriginalCenterPoint  = Row.CenterPoint;
            OriginalKeepX        = Row.KeepX;
            OriginalKeepY        = Row.KeepY;
            OriginalKeepZ        = Row.KeepZ;
            IsDirty = false;
        }

        public void Revert()
        {
            Row.X            = OriginalX;
            Row.Y            = OriginalY;
            Row.Z            = OriginalZ;
            Row.Zrange       = OriginalZrange;
            Row.MaxZDiff     = OriginalMaxZDiff;
            Row.Heading      = OriginalHeading;
            Row.TargetZone   = OriginalTargetZone;
            Row.TargetX      = OriginalTargetX;
            Row.TargetY      = OriginalTargetY;
            Row.TargetZ      = OriginalTargetZ;
            Row.UseNewZoning = OriginalUseNewZoning;
            Row.MinVert      = OriginalMinVert;
            Row.MaxVert      = OriginalMaxVert;
            Row.CenterPoint  = OriginalCenterPoint;
            Row.KeepX        = OriginalKeepX;
            Row.KeepY        = OriginalKeepY;
            Row.KeepZ        = OriginalKeepZ;
            IsDirty = false;
        }
    }
}
