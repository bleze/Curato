using Curato.Core;
using Curato.Data;
using Curato.Organizer;
using Microsoft.AspNetCore.Mvc;

namespace Curato.Api.Controllers;

/// <summary>
/// Read-only view of an already-scanned library, for the web UI (§11).
/// Includes a dry-run preview (§4: "nothing happens without the user seeing
/// the plan first") — any CuratoManaged Event/Trip that hasn't been
/// organized yet gets its <c>ProposedFolderPath</c> computed on the fly
/// (never persisted here), so the UI can show exactly where Organize would
/// put it before the user ever clicks the button.
///
/// Protected by the fallback auth policy (§15) — requires a logged-in session.
/// </summary>
[ApiController]
[Route("api")]
public sealed class LibraryController(
    LibraryOperationGate gate, ServerDatabase serverDatabase, GeocodeWarmupSignal geocodeWarmup) : ControllerBase
{
    public sealed record MediaItemDto(
        long Id, string RelativePath, string Kind, DateTime TakenAt, string TakenAtSource,
        string? LiveVideoRelativePath, string? Location, long? FavoriteCategoryId, bool IsDateOutlier);

    public sealed record EventDto(
        long Id, string Title, string NamingMode, string? FolderPath, string? ProposedFolderPath,
        DateTime StartAt, DateTime EndAt, string? Location, long? TripGroupId, bool NeedsDateReview,
        DateOnly? FolderDate, IReadOnlyList<MediaItemDto> Items);

    public sealed record TripGroupDto(
        long Id, string Title, string NamingMode, string? FolderPath, string? ProposedFolderPath,
        DateOnly StartDate, DateOnly EndDate, string? Location, bool NeedsDateReview, DateOnly? FolderDate,
        IReadOnlyList<EventDto> Events);

    public sealed record LibraryDto(
        IReadOnlyList<TripGroupDto> Trips, IReadOnlyList<EventDto> StandaloneEvents, DateTime? EarliestReliableTakenAt);

    /// <summary>
    /// True for an Adopted folder matching the standard "pre-digital scans"
    /// naming convention (see FolderTitleParser.IsBeforeDigitalScansFolder).
    /// One of two independent triggers for the "Needs dates fixed" badge —
    /// see ToEventDto, which also folds in EventDateOutlierDetector finding
    /// at least one bad-dated member (e.g. an otherwise normally-named
    /// Event whose range still spans years because of a stray item).
    /// Nudges toward the "Fix dates…" bulk action either way; never
    /// anything auto-changed.
    /// </summary>
    private static bool NeedsDateReview(string? folderPath) =>
        folderPath is not null && FolderTitleParser.IsBeforeDigitalScansFolder(FolderGrouper.GetLeafName(folderPath));

    /// <summary>
    /// Best-effort date parsed straight out of the folder's own name (e.g.
    /// "2023-06-29 Freja i Budapest" — FolderTitleParser.Parse, previously
    /// only used for its Title half). Backs the "Fix dates…" dialog's
    /// prefill: confirmed live that a normally-named, genuinely-dated
    /// folder with just a few bad-dated stray items (see
    /// EventDateOutlierDetector) still triggered the *library-wide*
    /// earliest-reliable-date fallback below, prefilling a value with no
    /// relation to this folder at all — when the folder's own name already
    /// says what the real date is, that beats guessing from anywhere else
    /// in the library.
    /// </summary>
    private static DateOnly? ParsedFolderDate(string? folderPath) =>
        folderPath is null ? null : FolderTitleParser.Parse(FolderGrouper.GetLeafName(folderPath)).Date;

    [HttpGet("library")]
    public ActionResult<LibraryDto> GetLibrary([FromQuery] string path)
    {
        if (!Directory.Exists(path))
        {
            return NotFound($"Folder not found: {path}");
        }

        var database = new LibraryDatabase(path);
        database.EnsureSchema();
        var query = new LibraryQueryService(database);
        var geocoder = new ReverseGeocoder(database, new NominatimClient());

        var mediaById = query.GetAllMediaItems().ToDictionary(m => m.Id);
        var favoriteCategoryAssignments = query.GetFavoriteCategoryAssignments();

        // The user's own "Home" label (Settings) wins over a real
        // reverse-geocode for anything GpsTripGate considers nearby —
        // confirmed live that Nominatim's own result for a real home address
        // can be as coarse as a whole county. Computed once per request.
        var homeLabel = new HomeLocationRepository(serverDatabase).Get();
        var homeLocation = GpsTripGate.DetectHomeLocation(mediaById.Values);

        // Cache-only (see ReverseGeocoder.TryGetCached) — a library view must
        // stay fast, not synchronously resolve every distinct place it was
        // ever photographed at, one at a time at Nominatim's 1 req/sec limit,
        // the first time anyone opens it after new GPS data lands. Real
        // resolution happens out-of-band in GeocodeWarmupBackgroundService,
        // which this request wakes at the end; an unresolved location is
        // simply null here until that catches up, and the next library view
        // picks up whatever it filled in since.
        // Memoized per ~1km bucket for this one request only to skip
        // redundant SQLite round-trips within a single view that might
        // reference the same place hundreds of times (every photo of a trip).
        var locationCache = new Dictionary<(double, double), string?>();
        string? ResolveLocation((double Lat, double Lon)? location)
        {
            if (location is not { } loc)
            {
                return null;
            }

            var bucket = (Math.Round(loc.Lat, 2), Math.Round(loc.Lon, 2));
            if (!locationCache.TryGetValue(bucket, out var placeName))
            {
                placeName = GpsTripGate.HomeOverrideLabel(homeLocation, homeLabel, loc) ?? geocoder.TryGetCached(loc.Lat, loc.Lon);
                locationCache[bucket] = placeName;
            }

            return placeName;
        }

        // Apple Live Photos (JPG+MOV pairs, §3's "no double files" rule):
        // a video that's paired to some photo is represented by that photo's
        // tile, never shown as its own — nothing on disk changes, this is
        // purely which items the grid enumerates.
        var pairedVideoIds = mediaById.Values
            .Where(m => m.LivePhotoVideoItemId is not null)
            .Select(m => m.LivePhotoVideoItemId!.Value)
            .ToHashSet();

        var events = query.GetAllEvents();
        var trips = query.GetAllTripGroups();
        var tripsById = trips.ToDictionary(t => t.Id);

        // FolderNameTemplate.RenderEventPath/RenderTripPath always compute
        // fresh from the current Title/dates, regardless of what's already
        // persisted in FolderPath — exactly what a "what would Organize do
        // right now" preview needs.
        string? ProposeEventPath(Event e) =>
            e.NamingMode != NamingMode.CuratoManaged || e.FolderPath is not null
                ? null
                : FolderNameTemplate.RenderEventPath(
                    e, e.TripGroupId is { } tripId ? tripsById.GetValueOrDefault(tripId) : null);

        string? ProposeTripPath(TripGroup t) =>
            t.NamingMode != NamingMode.CuratoManaged || t.FolderPath is not null
                ? null
                : FolderNameTemplate.RenderTripPath(t);

        MediaItemDto ToMediaItemDto(MediaItem m, bool isDateOutlier) => new(
            m.Id, m.RelativePath, m.Kind.ToString(), m.TakenAt, m.TakenAtSource.ToString(),
            m.LivePhotoVideoItemId is { } videoId && mediaById.TryGetValue(videoId, out var video)
                ? video.RelativePath
                : null,
            ResolveLocation(m.Latitude is { } lat && m.Longitude is { } lon ? (lat, lon) : null),
            favoriteCategoryAssignments.TryGetValue(m.Id, out var favoriteId) ? favoriteId : null,
            isDateOutlier);

        EventDto ToEventDto(Event e)
        {
            var members = e.MediaItemIds
                .Where(id => mediaById.ContainsKey(id) && !pairedVideoIds.Contains(id))
                .Select(id => mediaById[id])
                .ToList();

            // Per-item nudge for a normal, correctly-named folder where a
            // camera's clock just wasn't set right for one or two shots —
            // the ".Before" convention's own badge only covers a folder
            // that's *entirely* undated, not one bad apple in an otherwise
            // fine Event. See EventDateOutlierDetector for the heuristic.
            var outlierIds = EventDateOutlierDetector.FindOutlierMediaItemIds(
                members.Select(m => (m.Id, m.TakenAt, m.TakenAtSource)).ToList());

            // Folded together with the folder-naming signal rather than
            // shown as a separate badge — confirmed live: an Event whose
            // folder name is perfectly normal (no ".Before" convention) can
            // still have an absurd multi-year StartAt/EndAt range dragged
            // out by exactly the stray items EventDateOutlierDetector
            // already found, and the pill was the more visible of the two
            // signals to a user scanning the grid for "something's wrong
            // here", so it should fire for either reason.
            var needsDateReview = NeedsDateReview(e.FolderPath) || outlierIds.Count > 0;

            return new EventDto(
                e.Id, e.Title, e.NamingMode.ToString(), e.FolderPath, ProposeEventPath(e), e.StartAt, e.EndAt,
                ResolveLocation(GpsTripGate.RepresentativeLocation(e, mediaById)), e.TripGroupId, needsDateReview,
                ParsedFolderDate(e.FolderPath),
                members.Select(m => ToMediaItemDto(m, outlierIds.Contains(m.Id))).ToList());
        }

        var eventsById = events.ToDictionary(e => e.Id);
        var tripDtos = trips
            .Select(t =>
            {
                var eventDtos = t.EventIds
                    .Where(eventsById.ContainsKey)
                    .Select(id => ToEventDto(eventsById[id]))
                    .OrderBy(e => e.StartAt)
                    .ToList();

                // A Trip's own location is the average of whichever member
                // Events actually resolved one — a multi-country trip still
                // gets *a* representative point rather than none at all.
                var eventLocations = t.EventIds
                    .Where(eventsById.ContainsKey)
                    .Select(id => GpsTripGate.RepresentativeLocation(eventsById[id], mediaById))
                    .Where(loc => loc is not null)
                    .Select(loc => loc!.Value)
                    .ToList();
                var tripLocation = eventLocations.Count == 0
                    ? null
                    : ResolveLocation((eventLocations.Average(l => l.Lat), eventLocations.Average(l => l.Lon)));

                return new TripGroupDto(
                    t.Id, t.Title, t.NamingMode.ToString(), t.FolderPath, ProposeTripPath(t), t.StartDate, t.EndDate,
                    tripLocation, NeedsDateReview(t.FolderPath) || eventDtos.Any(ev => ev.NeedsDateReview),
                    ParsedFolderDate(t.FolderPath), eventDtos);
            })
            .OrderBy(t => t.StartDate)
            .ToList();

        var standaloneEvents = events
            .Where(e => e.TripGroupId is null)
            .Select(ToEventDto)
            .OrderBy(e => e.StartAt)
            .ToList();

        var earliestReliableTakenAt = query.GetEarliestReliableTakenAt();

        // Resolve whatever this view couldn't name yet; the next view shows it.
        geocodeWarmup.Request();

        return Ok(new LibraryDto(tripDtos, standaloneEvents, earliestReliableTakenAt));
    }

    public sealed record SetTakenAtRequest(string Path, long MediaItemId, DateTime TakenAt);

    /// <summary>
    /// Manual last-resort fix for a MediaItem whose Exif is missing/wrong
    /// (§1's TakenAtSource.Manual) — e.g. photos whose sharing/transfer path
    /// stripped DateTimeOriginal entirely, which no automatic fallback can
    /// recover. Never moves the item into a different Event even if the
    /// correction lands it on another day; see LibraryRepository.SetTakenAt.
    /// </summary>
    [HttpPost("media-items/taken-at")]
    public IActionResult SetTakenAt([FromBody] SetTakenAtRequest request)
    {
        if (!Directory.Exists(request.Path))
        {
            return NotFound($"Folder not found: {request.Path}");
        }

        var database = new LibraryDatabase(request.Path);
        database.EnsureSchema();
        var repository = new LibraryRepository(database);

        return repository.SetTakenAt(request.MediaItemId, request.TakenAt)
            ? NoContent()
            : NotFound($"No MediaItem with id {request.MediaItemId}");
    }

    public sealed record ResetTakenAtRequest(string Path, long MediaItemId);
    public sealed record ResetTakenAtResponse(DateTime TakenAt, string TakenAtSource);

    /// <summary>
    /// Recovers a MediaItem's true date after a bad manual edit (or a bad
    /// self-heal, or anything else) by re-reading the real Exif/video
    /// metadata straight off the actual file — the file itself is never
    /// written to by anything in Curato, so its own embedded date is always
    /// the ground truth to fall back to; there's no separate "undo history"
    /// to maintain because none is needed. Persisted via
    /// LibraryRepository.SetTakenAt with the *real* detected source (not
    /// Manual), so the corrected item stays eligible for any future
    /// automatic repair pass a Manual-sourced date is deliberately exempt
    /// from — this is meant to look exactly like a fresh scan found it.
    /// </summary>
    [HttpPost("media-items/reset-taken-at")]
    public IActionResult ResetTakenAt([FromBody] ResetTakenAtRequest request)
    {
        if (!Directory.Exists(request.Path))
        {
            return NotFound($"Folder not found: {request.Path}");
        }

        var database = new LibraryDatabase(request.Path);
        database.EnsureSchema();
        var query = new LibraryQueryService(database);
        var item = query.GetMediaItem(request.MediaItemId);
        if (item is null)
        {
            return NotFound($"No MediaItem with id {request.MediaItemId}");
        }

        var fullPath = System.IO.Path.Combine(request.Path, item.RelativePath);
        if (!System.IO.File.Exists(fullPath))
        {
            return NotFound($"File no longer exists on disk: {item.RelativePath}");
        }

        var (takenAt, source) = Curato.Media.MediaFileScanner.ReadTakenAt(fullPath, item.Kind);

        var repository = new LibraryRepository(database);
        repository.SetTakenAt(request.MediaItemId, takenAt, source);
        return Ok(new ResetTakenAtResponse(takenAt, source.ToString()));
    }

    public sealed record FixEventDatesRequest(string Path, IReadOnlyList<long> EventIds, DateTime TakenAt);

    /// <summary>
    /// Bulk sibling of <see cref="SetTakenAt"/> for a whole folder of
    /// undated/mis-dated scans at once (e.g. a legacy "pre-1998" album) —
    /// every MediaItem in every given Event gets set to the exact same
    /// TakenAt. See LibraryRepository.SetTakenAtForEvents for why this
    /// doesn't try to preserve/re-derive relative ordering.
    /// </summary>
    [HttpPost("events/fix-dates")]
    public IActionResult FixEventDates([FromBody] FixEventDatesRequest request)
    {
        if (!Directory.Exists(request.Path))
        {
            return NotFound($"Folder not found: {request.Path}");
        }

        var database = new LibraryDatabase(request.Path);
        database.EnsureSchema();
        var repository = new LibraryRepository(database);

        repository.SetTakenAtForEvents(request.EventIds, request.TakenAt);
        return NoContent();
    }

    public sealed record RotateRequest(string Path, long MediaItemId, int DeltaDegrees);

    /// <summary>
    /// The Lightbox toolbar's Rotate Left/Right buttons — a pure database
    /// write (PLAN.md §10: non-destructive, the original file is never
    /// touched), same mechanism Picasa-imported rotate edits already use.
    /// See LibraryRepository.RotateMediaItem.
    /// </summary>
    [HttpPost("media-items/rotate")]
    public IActionResult Rotate([FromBody] RotateRequest request)
    {
        if (!Directory.Exists(request.Path))
        {
            return NotFound($"Folder not found: {request.Path}");
        }

        var database = new LibraryDatabase(request.Path);
        database.EnsureSchema();
        new LibraryRepository(database).RotateMediaItem(request.MediaItemId, request.DeltaDegrees);
        return NoContent();
    }

    public sealed record MoveMediaItemToEventRequest(string Path, long MediaItemId, long? TargetEventId);

    /// <summary>
    /// The Lightbox's "Move to Event" picker — manually fixes a wrong
    /// grouping (e.g. a since-corrected timestamp that no longer matches its
    /// Event's other members). See LibraryRepository.MoveMediaItemToEvent for
    /// why this refuses to touch either side once it has a real FolderPath.
    /// </summary>
    [HttpPost("media-items/move-to-event")]
    public IActionResult MoveMediaItemToEvent([FromBody] MoveMediaItemToEventRequest request)
    {
        if (!Directory.Exists(request.Path))
        {
            return NotFound($"Folder not found: {request.Path}");
        }

        var database = new LibraryDatabase(request.Path);
        database.EnsureSchema();
        var repository = new LibraryRepository(database);
        var outcome = repository.MoveMediaItemToEvent(request.MediaItemId, request.TargetEventId);

        // A brand-new standalone Event (targetEventId was null) gets the
        // exact same "Afternoon" → "Afternoon · Lejre Kommune" location
        // enrichment a normal Scan's own clustering already applies —
        // confirmed live as a real inconsistency otherwise: splitting a
        // photo out this way landed it with a plain time-of-day title even
        // though every other auto-formed Event right next to it says where.
        if (outcome is { Result: MoveMediaItemResult.Success, EventId: { } newEventId } && request.TargetEventId is null)
        {
            var query = new LibraryQueryService(database);
            var newEvent = query.GetAllEvents().SingleOrDefault(e => e.Id == newEventId);
            if (newEvent is not null)
            {
                var itemsById = query.GetAllMediaItems().ToDictionary(i => i.Id);
                var homeLocation = GpsTripGate.DetectHomeLocation(itemsById.Values);
                var homeLabel = new HomeLocationRepository(serverDatabase).Get();
                new ScanService(repository, query, database, homeLabel: homeLabel)
                    .EnrichAutoTitlesWithLocation([newEvent], itemsById, homeLocation);
                repository.SetAutoEventTitle(newEvent.Id, newEvent.Title);
            }
        }

        return outcome.Result switch
        {
            MoveMediaItemResult.Success => NoContent(),
            MoveMediaItemResult.MediaItemNotFound => NotFound($"No MediaItem with id {request.MediaItemId}"),
            MoveMediaItemResult.TargetEventNotFound => NotFound($"No Event with id {request.TargetEventId}"),
            _ => StatusCode(500)
        };
    }

    public sealed record MoveMediaItemsToEventRequest(string Path, IReadOnlyList<long> MediaItemIds, long TargetEventId);

    /// <summary>
    /// Bulk counterpart to <see cref="MoveMediaItemToEvent"/> — moving a
    /// whole range of individually-selected photos one at a time was
    /// reported as tiresome. See LibraryRepository.MoveMediaItemsToEvent:
    /// unlike the single-item move, this never creates a new Event (the UI
    /// only offers it against an existing target, same as merging Events).
    /// </summary>
    [HttpPost("media-items/move-to-event-bulk")]
    public IActionResult MoveMediaItemsToEvent([FromBody] MoveMediaItemsToEventRequest request)
    {
        if (!Directory.Exists(request.Path))
        {
            return NotFound($"Folder not found: {request.Path}");
        }

        var database = new LibraryDatabase(request.Path);
        database.EnsureSchema();
        var results = new LibraryRepository(database).MoveMediaItemsToEvent(request.MediaItemIds, request.TargetEventId);

        if (results.Count > 0 && results[0] == MoveMediaItemResult.TargetEventNotFound)
        {
            return NotFound($"No Event with id {request.TargetEventId}");
        }

        return NoContent();
    }

    public sealed record CreateTripGroupRequest(string Path, IReadOnlyList<long> EventIds);

    /// <summary>
    /// Manually groups a range of Events into a Trip — the escape hatch for
    /// whenever GPS-gated auto-formation (ScanService) doesn't apply. See
    /// LibraryRepository.CreateTripGroup.
    /// </summary>
    [HttpPost("trips")]
    public IActionResult CreateTripGroup([FromBody] CreateTripGroupRequest request)
    {
        if (!Directory.Exists(request.Path))
        {
            return NotFound($"Folder not found: {request.Path}");
        }

        var database = new LibraryDatabase(request.Path);
        database.EnsureSchema();
        var (result, trip) = new LibraryRepository(database).CreateTripGroup(request.EventIds);

        return result switch
        {
            CreateTripGroupResult.Success => Ok(trip),
            CreateTripGroupResult.NoEventsGiven => BadRequest("Select at least one Event to group into a Trip."),
            CreateTripGroupResult.EventNotFound => NotFound("One of the selected Events no longer exists."),
            CreateTripGroupResult.EventAlreadyInATrip => Conflict("One of the selected Events already belongs to a Trip — ungroup it first."),
            _ => StatusCode(500)
        };
    }

    public sealed record AddEventToTripGroupRequest(string Path, long EventId);

    /// <summary>
    /// Adds a standalone Event into an already-existing Trip — the
    /// counterpart to <see cref="CreateTripGroup"/> for when the Trip it
    /// belongs with already exists (e.g. auto-formation was too short on its
    /// own to extend it, or it was manually split out). See
    /// LibraryRepository.AddEventToTripGroup.
    /// </summary>
    [HttpPost("trips/{tripGroupId:long}/add-event")]
    public IActionResult AddEventToTripGroup(long tripGroupId, [FromBody] AddEventToTripGroupRequest request)
    {
        if (!Directory.Exists(request.Path))
        {
            return NotFound($"Folder not found: {request.Path}");
        }

        var database = new LibraryDatabase(request.Path);
        database.EnsureSchema();
        var result = new LibraryRepository(database).AddEventToTripGroup(request.EventId, tripGroupId);

        return result switch
        {
            AddEventToTripGroupResult.Success => NoContent(),
            AddEventToTripGroupResult.EventNotFound => NotFound($"No Event with id {request.EventId}"),
            AddEventToTripGroupResult.TripGroupNotFound => NotFound($"No TripGroup with id {tripGroupId}"),
            AddEventToTripGroupResult.EventAlreadyInATrip => Conflict("That Event already belongs to a Trip — ungroup it first."),
            _ => StatusCode(500)
        };
    }

    public sealed record UngroupTripRequest(string Path);

    /// <summary>Undoes a manually- or automatically-formed Trip — see LibraryRepository.UngroupTripGroup.</summary>
    [HttpPost("trips/{tripGroupId:long}/ungroup")]
    public IActionResult UngroupTripGroup(long tripGroupId, [FromBody] UngroupTripRequest request)
    {
        if (!Directory.Exists(request.Path))
        {
            return NotFound($"Folder not found: {request.Path}");
        }

        var database = new LibraryDatabase(request.Path);
        database.EnsureSchema();

        return new LibraryRepository(database).UngroupTripGroup(tripGroupId)
            ? NoContent()
            : NotFound($"No TripGroup with id {tripGroupId}");
    }

    public sealed record RemoveEventFromTripRequest(string Path);

    /// <summary>Ejects one Event from its Trip, back to standalone — see LibraryRepository.RemoveEventFromTrip.</summary>
    [HttpPost("events/{eventId:long}/remove-from-trip")]
    public IActionResult RemoveEventFromTrip(long eventId, [FromBody] RemoveEventFromTripRequest request)
    {
        if (!Directory.Exists(request.Path))
        {
            return NotFound($"Folder not found: {request.Path}");
        }

        var database = new LibraryDatabase(request.Path);
        database.EnsureSchema();

        return new LibraryRepository(database).RemoveEventFromTrip(eventId)
            ? NoContent()
            : NotFound($"No Event with id {eventId} currently in a Trip");
    }

    public sealed record MergeEventRequest(string Path, long SourceEventId, long TargetEventId);

    /// <summary>
    /// Gathers a wrongly-split Event's members into another Event in one
    /// action — e.g. a bad clustering gap, or a batch of photos someone else
    /// shared with wrong iCloud dates that landed in their own Event instead
    /// of joining the real one. See LibraryRepository.MergeEventInto.
    /// </summary>
    [HttpPost("events/merge")]
    public IActionResult MergeEventInto([FromBody] MergeEventRequest request)
    {
        if (!Directory.Exists(request.Path))
        {
            return NotFound($"Folder not found: {request.Path}");
        }

        var database = new LibraryDatabase(request.Path);
        database.EnsureSchema();
        var result = new LibraryRepository(database).MergeEventInto(request.SourceEventId, request.TargetEventId);

        return result switch
        {
            MergeEventResult.Success => NoContent(),
            MergeEventResult.SourceEqualsTarget => BadRequest("An Event can't be merged into itself."),
            MergeEventResult.SourceEventNotFound => NotFound($"No Event with id {request.SourceEventId}"),
            MergeEventResult.TargetEventNotFound => NotFound($"No Event with id {request.TargetEventId}"),
            _ => StatusCode(500)
        };
    }

    public sealed record RenameEventRequest(string Path, long EventId, string Title);
    public sealed record RenameTripGroupRequest(string Path, long TripGroupId, string Title);

    /// <summary>
    /// Manual title edit for an Event. Before Organize, this is a pure
    /// database write (there's no folder yet); afterward, it also renames the
    /// Event's real folder on disk to match — see <see cref="RenameService"/>.
    /// Guarded by the same <see cref="LibraryOperationGate"/> as Scan/
    /// Organize/Upload since, once organized, this moves a real folder.
    /// </summary>
    [HttpPost("events/rename")]
    public async Task<IActionResult> RenameEvent([FromBody] RenameEventRequest request)
    {
        if (!Directory.Exists(request.Path))
        {
            return NotFound($"Folder not found: {request.Path}");
        }

        using var release = await gate.AcquireAsync(request.Path);
        var database = new LibraryDatabase(request.Path);
        database.EnsureSchema();

        var service = new RenameService(
            database, new LibraryQueryService(database), new LibraryRepository(database), new OrganizeRepository(database));

        var (success, errorMessage) = service.RenameEvent(request.EventId, request.Title);
        return success ? NoContent() : BadRequest(errorMessage);
    }

    /// <summary>Manual title edit for a TripGroup — see <see cref="RenameEvent"/> and <see cref="RenameService"/>.</summary>
    [HttpPost("trips/rename")]
    public async Task<IActionResult> RenameTripGroup([FromBody] RenameTripGroupRequest request)
    {
        if (!Directory.Exists(request.Path))
        {
            return NotFound($"Folder not found: {request.Path}");
        }

        using var release = await gate.AcquireAsync(request.Path);
        var database = new LibraryDatabase(request.Path);
        database.EnsureSchema();

        var service = new RenameService(
            database, new LibraryQueryService(database), new LibraryRepository(database), new OrganizeRepository(database));

        var (success, errorMessage) = service.RenameTripGroup(request.TripGroupId, request.Title);
        return success ? NoContent() : BadRequest(errorMessage);
    }
}
