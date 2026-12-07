#nullable enable

namespace TheWanderLustWebAPI.Services
{
    /// <summary>A place photo ready to send to the client.</summary>
    public sealed record PlacePhoto(byte[] Bytes, string ContentType, PhotoCredit? Credit = null);

    /// <summary>
    /// Turns a Google place id straight into its main photo, so clients only
    /// need one image URL per place (no details lookup first).
    ///
    /// Nothing is kept: Google's terms allow storing place ids, not photos or
    /// photo names. Clients hold a photo in memory while they're open.
    /// </summary>
    public class PlacePhotoService
    {
        private readonly GooglePlacesClient _places;

        public PlacePhotoService(GooglePlacesClient places)
        {
            _places = places;
        }

        /// <summary>
        /// Returns the place's main photo, or null when the place has no photo.
        /// Throws HttpRequestException when Google can't be reached.
        /// </summary>
        public async Task<PlacePhoto?> GetPhotoAsync(string placeId, CancellationToken cancellationToken)
        {
            // Only the photos field: far lighter than the full details request.
            var place = await _places.GetPlaceAsync(placeId, "photos", cancellationToken);
            var info = place?.Photos?.FirstOrDefault(p => GooglePlacesClient.IsPhotoName(p.Name));
            if (info == null)
                return null;

            var photo = await _places.DownloadPhotoAsync(info.Name!, cancellationToken)
                ?? throw new HttpRequestException($"Google photo request failed for place {placeId}.");
            return photo with { Credit = PhotoCredit.FromAuthors(info.AuthorAttributions) };
        }
    }
}
