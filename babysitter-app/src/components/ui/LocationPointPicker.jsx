import { useCallback, useEffect, useRef, useState } from 'react';
import { MapContainer, TileLayer, Marker, useMap, useMapEvents } from 'react-leaflet';
import L from 'leaflet';
import 'leaflet/dist/leaflet.css';
import { useToast } from './ToastContext';
import styles from './location-point-picker.module.css';

/**
 * Parent-side location point picker (Phase F-UI-15).
 * Unlike MapRadiusPicker (shared with the sitter's availability screen),
 * this component has NO radius circle — parents pin an exact home location.
 * Features: draggable pin, GPS "locate me" FAB, Nominatim reverse geocoding.
 */

const customPinIcon = L.divIcon({
  className: 'custom-leaflet-pin',
  html: `
    <div style="
      position: relative;
      width: 32px;
      height: 32px;
      background: #E8622A;
      border: 3px solid #FFFFFF;
      border-radius: 50% 50% 50% 0;
      transform: rotate(-45deg);
      box-shadow: 0 4px 14px rgba(232, 98, 42, 0.45);
      display: flex;
      align-items: center;
      justify-content: center;
      cursor: pointer;
    ">
      <div style="
        width: 10px;
        height: 10px;
        background: #FFFFFF;
        border-radius: 50%;
        transform: rotate(45deg);
      "></div>
    </div>
  `,
  iconSize: [32, 32],
  iconAnchor: [16, 32],
  popupAnchor: [0, -32],
});

function isValidLatLng(lat, lng) {
  return (
    typeof lat === 'number' &&
    typeof lng === 'number' &&
    Number.isFinite(lat) &&
    Number.isFinite(lng) &&
    lat >= -90 &&
    lat <= 90 &&
    lng >= -180 &&
    lng <= 180
  );
}

/** Captures map clicks (click-to-place the home pin). */
function MapEventsHandler({ onPick }) {
  useMapEvents({
    click(e) {
      onPick({ lat: e.latlng.lat, lng: e.latlng.lng });
    },
  });
  return null;
}

/**
 * Recenters the single Leaflet map instance ONLY when lat/lng actually change.
 * Uses primitive deps + epsilon ref check so unrelated re-renders (typing, tile
 * loading flags, dropdown toggles) never call setView() or interrupt tile loads.
 */
function MapRecenter({ lat, lng }) {
  const map = useMap();
  const lastCenteredRef = useRef({ lat, lng });

  useEffect(() => {
    if (!isValidLatLng(lat, lng)) return;
    const prev = lastCenteredRef.current;
    const changed =
      Math.abs(prev.lat - lat) > 1e-6 ||
      Math.abs(prev.lng - lng) > 1e-6;
    if (!changed) return;
    lastCenteredRef.current = { lat, lng };
    map.setView([lat, lng], map.getZoom(), { animate: true });
  }, [lat, lng, map]);

  return null;
}

/**
 * Keeps Leaflet container size accurate across mobile viewport resizes and
 * container visibility transitions without recreating the map instance.
 */
function MapResizeObserver() {
  const map = useMap();

  useEffect(() => {
    const container = map.getContainer();
    if (!container) return undefined;

    const rafId = window.requestAnimationFrame(() => {
      map.invalidateSize({ animate: false });
    });

    let observer = null;
    if (typeof ResizeObserver !== 'undefined') {
      observer = new ResizeObserver(() => {
        map.invalidateSize({ animate: false });
      });
      observer.observe(container);
    }

    return () => {
      window.cancelAnimationFrame(rafId);
      if (observer) observer.disconnect();
    };
  }, [map]);

  return null;
}

export default function LocationPointPicker({
  center = { lat: 33.6844, lng: 73.0479 },
  value,
  address,
  onChange,
  onResolved,
  showSearch = false,
  showMap = true,
}) {
  const toast = useToast();
  const [locating, setLocating] = useState(false);
  const [query, setQuery] = useState('');
  const [searching, setSearching] = useState(false);
  const [searchResults, setSearchResults] = useState([]);
  // Monotonic sequence ID + AbortController so superseded geocode requests can
  // never overwrite a newer selection.
  const geocodeSeqRef = useRef(0);
  const geocodeAbortRef = useRef(null);
  const searchAbortRef = useRef(null);
  // Latest resolved address text for the live-pin display.
  const [localAddress, setLocalAddress] = useState('');
  const [tilesLoading, setTilesLoading] = useState(false);
  const [tileError, setTileError] = useState(false);

  const displayedAddress = address !== undefined ? address : localAddress;

  useEffect(() => {
    return () => {
      geocodeSeqRef.current += 1;
      if (geocodeAbortRef.current) geocodeAbortRef.current.abort();
      if (searchAbortRef.current) searchAbortRef.current.abort();
    };
  }, []);

  const activePosition =
    value && isValidLatLng(value.lat, value.lng)
      ? value
      : center;

  const lat = isValidLatLng(activePosition?.lat, activePosition?.lng) ? activePosition.lat : 33.6844;
  const lng = isValidLatLng(activePosition?.lat, activePosition?.lng) ? activePosition.lng : 73.0479;

  /**
   * Reverse geocode via free Nominatim (OpenStreetMap) — no API key needed.
   * Extracts the closest human-readable address plus the broader city.
   * Respects AbortSignal so superseded requests cancel cleanly.
   */
  const resolveAddress = useCallback(async (point, signal) => {
    try {
      const url =
        `https://nominatim.openstreetmap.org/reverse?format=jsonv2` +
        `&lat=${point.lat}&lon=${point.lng}&zoom=16&addressdetails=1`;
      const res = await fetch(url, {
        headers: { Accept: 'application/json' },
        signal,
      });
      if (!res.ok) throw new Error(`Nominatim ${res.status}`);
      const data = await res.json();
      const a = data?.address || {};
      const city =
        a.city || a.town || a.village || a.municipality || a.county || null;
      const label =
        data?.display_name ||
        [a.road, a.suburb, a.neighbourhood].filter(Boolean).join(', ') ||
        null;
      if (!label && !city) throw new Error('No address found');
      return { lat: point.lat, lng: point.lng, address: label, city };
    } catch (err) {
      if (err?.name === 'AbortError') return null;
      return { lat: point.lat, lng: point.lng, address: null, city: null };
    }
  }, []);

  /**
   * Single entry point for any new pin location (map click, drag, GPS, search pick).
   * When `known` metadata (e.g., from forward-geocode dropdown) is supplied, it
   * updates coordinates + label atomically with zero competing reverse-geocode call.
   */
  const handleNewPoint = useCallback(
    async (point, known = null, source = 'map_pin') => {
      if (!point || !isValidLatLng(point.lat, point.lng)) return;

      const seq = ++geocodeSeqRef.current;
      if (geocodeAbortRef.current) {
        geocodeAbortRef.current.abort();
        geocodeAbortRef.current = null;
      }

      const immediateAddress = known?.address ?? null;
      const immediateCity = known?.city ?? null;

      if (onChange) {
        onChange({
          lat: point.lat,
          lng: point.lng,
          address: immediateAddress,
          city: immediateCity,
          source,
        });
      }

      if (immediateAddress || immediateCity) {
        const display = immediateAddress || immediateCity;
        setLocalAddress(display);
        if (onResolved) {
          onResolved({
            lat: point.lat,
            lng: point.lng,
            address: immediateAddress,
            city: immediateCity,
            source,
          });
        }
        toast.success(immediateCity ? `Location set: ${immediateCity}` : 'Location set');
        return;
      }

      // Clear stale label immediately while reverse-geocoding the new coordinates.
      setLocalAddress('');
      const controller = new AbortController();
      geocodeAbortRef.current = controller;

      const resolved = await resolveAddress(point, controller.signal);
      if (!resolved || seq !== geocodeSeqRef.current) return; // superseded or aborted

      const label = resolved.address || resolved.city || '';
      setLocalAddress(label);
      if (onResolved) onResolved({ ...resolved, source });
      if (label) {
        toast.success(resolved.city ? `Location set: ${resolved.city}` : 'Location set');
      } else {
        toast.info('Pin placed — address lookup unavailable here.');
      }
    },
    [onChange, onResolved, resolveAddress, toast]
  );

  /** Forward geocode via Nominatim — search an area name and show results dropdown. */
  const handleSearch = useCallback(async () => {
    const trimmed = query.trim();
    if (!trimmed || searching) return;
    if (searchAbortRef.current) searchAbortRef.current.abort();
    const controller = new AbortController();
    searchAbortRef.current = controller;

    setSearching(true);
    setSearchResults([]);
    try {
      const url =
        `https://nominatim.openstreetmap.org/search?format=jsonv2&addressdetails=1` +
        `&q=${encodeURIComponent(trimmed)}&limit=5`;
      const res = await fetch(url, {
        headers: { 'Accept-Language': 'en' },
        signal: controller.signal,
      });
      if (!res.ok) throw new Error(`Nominatim search failed (${res.status})`);
      const data = await res.json();
      if (!Array.isArray(data) || data.length === 0) {
        toast.warning('No results found. Try a different area name.');
        return;
      }
      setSearchResults(
        data
          .map((r) => {
            const a = r?.address || {};
            const parsedLat = parseFloat(r.lat);
            const parsedLng = parseFloat(r.lon);
            if (!isValidLatLng(parsedLat, parsedLng)) return null;
            return {
              display: r.display_name,
              city: a.city || a.town || a.village || a.municipality || a.county || null,
              lat: parsedLat,
              lng: parsedLng,
            };
          })
          .filter(Boolean)
      );
    } catch (err) {
      if (err?.name !== 'AbortError') {
        toast.warning('Search failed. Check your connection and try again.');
      }
    } finally {
      if (searchAbortRef.current === controller) {
        searchAbortRef.current = null;
        setSearching(false);
      }
    }
  }, [query, searching, toast]);

  /** Pick a result from the autocomplete dropdown — update pin + address atomically. */
  const handleSearchPick = useCallback(
    (result) => {
      setSearchResults([]);
      handleNewPoint(
        { lat: result.lat, lng: result.lng },
        { address: result.display, city: result.city },
        'search'
      );
    },
    [handleNewPoint]
  );

  /** GPS "Locate Me" — pan the map and drop the pin on the live position. */
  const handleLocateMe = useCallback(() => {
    if (!navigator.geolocation) {
      toast.warning('Geolocation is not supported by this browser.');
      return;
    }
    setLocating(true);
    toast.info('Finding your location...');
    navigator.geolocation.getCurrentPosition(
      (pos) => {
        setLocating(false);
        handleNewPoint(
          { lat: pos.coords.latitude, lng: pos.coords.longitude },
          null,
          'gps'
        );
      },
      (err) => {
        setLocating(false);
        if (err?.code === 1) {
          toast.warning('Location permission denied. Enable location access or pick on the map.');
        } else if (err?.code === 3) {
          toast.warning('Location request timed out. Try again or pick on the map.');
        } else {
          toast.warning('Location unavailable. Drop the pin manually.');
        }
      },
      { enableHighAccuracy: true, timeout: 10000, maximumAge: 0 }
    );
  }, [handleNewPoint, toast]);

  return (
    <div className={styles.wrap}>
      {/* Search + GPS — two-row responsive layout to prevent mobile overflow */}
      {showSearch && (
        <div className={styles.searchRow}>
          {/* Row 1: Search Input + Search Button */}
          <div className={styles.searchInputRow}>
            <input
              type="text"
              className={styles.searchInput}
              placeholder="Search for your area..."
              value={query}
              onChange={(e) => setQuery(e.target.value)}
              onKeyDown={(e) => { if (e.key === 'Enter') handleSearch(); }}
              aria-label="Search for your area"
            />
            <button
              type="button"
              className={styles.searchBtn}
              onClick={handleSearch}
              disabled={searching || !query.trim()}
            >
              {searching ? 'Searching...' : 'Search'}
            </button>
          </div>
          {/* Row 2: Use my location (full width below) */}
          <button
            type="button"
            className={styles.gpsBtn}
            onClick={handleLocateMe}
            disabled={locating}
            aria-label="Use my current location"
            title="Use my current location"
          >
            {locating ? (
              <span className={styles.spinner} />
            ) : (
              <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.4" strokeLinecap="round" strokeLinejoin="round">
                <circle cx="12" cy="12" r="3.2" fill="currentColor" stroke="none" />
                <circle cx="12" cy="12" r="7.5" />
                <line x1="12" y1="1.5" x2="12" y2="4.5" />
                <line x1="12" y1="19.5" x2="12" y2="22.5" />
                <line x1="1.5" y1="12" x2="4.5" y2="12" />
                <line x1="19.5" y1="12" x2="22.5" y2="12" />
              </svg>
            )}
            <span>Use my location</span>
          </button>
        </div>
      )}

      {/* Autocomplete dropdown — shows Nominatim search results */}
      {searchResults.length > 0 && (
        <ul className={styles.searchDropdown}>
          {searchResults.map((r, i) => (
            <li
              key={`${r.lat}-${r.lng}-${i}`}
              className={styles.searchDropdownItem}
              onClick={() => handleSearchPick(r)}
            >
              📍 {r.display}
            </li>
          ))}
        </ul>
      )}

      {/* Map canvas — only rendered when showMap is true; pin-drop only, NO radius circle */}
      {showMap && (
        <>
          <MapContainer
            center={[lat, lng]}
            zoom={13}
            scrollWheelZoom={true}
            className={styles.realMapContainer}
            style={{
              height: '250px',
              width: '100%',
              borderRadius: '12px',
              marginTop: '12px',
              overflow: 'hidden',
              boxShadow: 'inset 0 2px 4px rgb(var(--shadow-ink-rgb) / 0.06)',
            }}
          >
            <TileLayer
              attribution='&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap</a>'
              url="https://{s}.tile.openstreetmap.org/{z}/{x}/{y}.png"
              eventHandlers={{
                loading: () => { setTilesLoading(true); },
                load: () => { setTilesLoading(false); setTileError(false); },
                tileerror: () => { setTilesLoading(false); setTileError(true); },
              }}
            />

            {/* Exact home-location pin — draggable, NO radius circle (parent = point, not area) */}
            <Marker
              position={[lat, lng]}
              icon={customPinIcon}
              draggable
              eventHandlers={{
                dragend(e) {
                  const marker = e.target;
                  if (marker) {
                    const p = marker.getLatLng();
                    handleNewPoint({ lat: p.lat, lng: p.lng }, null, 'map_drag');
                  }
                },
              }}
            />

            <MapResizeObserver />
            <MapRecenter lat={lat} lng={lng} />
            <MapEventsHandler onPick={(p) => handleNewPoint(p, null, 'map_pin')} />
          </MapContainer>

          {/* Coordinates chip — bottom-left */}
          <div className={styles.coords}>
            {lat.toFixed(4)}, {lng.toFixed(4)}
          </div>
          {tilesLoading && (
            <div style={{ fontSize: 11, color: 'var(--color-text-secondary)', marginTop: 4 }} role="status">
              Loading OpenStreetMap tiles...
            </div>
          )}
          {tileError && (
            <div style={{ fontSize: 11, color: '#b91c1c', marginTop: 4 }} role="alert">
              Map tiles had trouble loading. You can still place or drag the pin, or search an area above.
            </div>
          )}
        </>
      )}

      {/* Live Pin Display — shows resolved address or prompt text (BELOW the map) */}
      <div className={styles.livePinDisplay}>
        <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="var(--color-primary)" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round" style={{ flexShrink: 0 }}>
          <path d="M21 10c0 7-9 13-9 13s-9-6-9-13a9 9 0 0 1 18 0z" />
          <circle cx="12" cy="10" r="3" />
        </svg>
        <span className={styles.livePinText}>
          {displayedAddress || 'Tap the map or search to set your location'}
        </span>
        {displayedAddress && (
          <span className={styles.livePinBadge}>LIVE PIN</span>
        )}
      </div>
    </div>
  );
}
