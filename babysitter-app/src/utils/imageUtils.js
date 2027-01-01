/**
 * Image URL resolution utility — Phase F-UI-11.
 * Resolves relative, type-prefixed, or GUID image paths to the backend Swagger endpoint:
 * GET /api/images/{type}/{filename}
 */

const STOCK_DEFAULT_FILENAMES = new Set([
  'default.jpg',
  'default_parent.jpg',
  'default_parent.jpg.jpg',
  'default_sitter.jpg',
  'default_sitters.jpg',
  'default_child.jpg',
  'default_childrens.jpg.jpg',
  'sitter1.jpg',
  'sitter2.jpg',
  'sitter3.jpg',
  'parent1.jpg',
  'parent2.jpg',
  'parent3.jpg',
  'parent4.jpg',
  'baby1.jpg',
  'baby2.jpg',
  'baby3.jpg',
  'baby4.jpg',
  'baby_default.jpg',
]);

const STOCK_DEFAULT_SUBSTRINGS = [
  'default_parent',
  'default_sitter',
  'defaultsitter',
  'default_sitters',
  'default_child',
  'baby_default',
  'default-avatar',
  'eidsst',
  'eidparent',
];

/**
 * Generates 1–2 uppercase initials from an account holder's name.
 * Examples:
 * - "Amina Tariq" -> "AT"
 * - "Hira Malik" -> "HM"
 * - "Usman Khalid" -> "UK"
 * - "Amina" -> "A"
 */
export function getInitials(name, fallback = 'U') {
  if (!name || typeof name !== 'string') return fallback;
  const parts = name.trim().split(/\s+/).filter(Boolean);
  if (parts.length === 0) return fallback;
  if (parts.length === 1) return parts[0].charAt(0).toUpperCase();
  return (parts[0].charAt(0) + parts[parts.length - 1].charAt(0)).toUpperCase();
}

export function getAvatarUrl(pic, defaultType = 'Parents') {
  if (!pic || typeof pic !== 'string') return null;

  const trimmed = pic.trim();
  const lower = trimmed.toLowerCase();
  if (
    !lower ||
    lower === 'null' ||
    lower === 'undefined' ||
    lower.includes('..') ||
    STOCK_DEFAULT_SUBSTRINGS.some((token) => lower.includes(token))
  ) {
    return null;
  }

  // Handle external or data URIs
  if (lower.startsWith('http://') || lower.startsWith('https://') || lower.startsWith('data:image/')) {
    return trimmed;
  }

  // Reject other non-path data/javascript/blob schemes that are not valid image URLs
  if (lower.startsWith('data:') || lower.startsWith('javascript:')) {
    return null;
  }

  // Normalize Windows path backslashes: e.g. "Parents\pic.jpg" -> "Parents/pic.jpg"
  const clean = trimmed.replace(/\\/g, '/').replace(/^\/+/, '');
  if (!clean) return null;

  // Collapse any accidental duplicate folder prefix (e.g. "Sitters/Sitters/file.jpg")
  const parts = clean.split('/').filter(Boolean);
  if (parts.length === 0) return null;

  const filename = parts[parts.length - 1];
  const lowerFilename = filename.toLowerCase();
  if (!filename || STOCK_DEFAULT_FILENAMES.has(lowerFilename)) {
    return null;
  }

  // Require an image-like filename extension for relative paths so malformed strings fall back to initials
  if (!/\.(jpg|jpeg|png|gif|webp|svg)$/i.test(filename)) {
    return null;
  }

  if (parts.length >= 2) {
    const type = parts[parts.length - 2];
    return `/api/images/${type}/${filename}`;
  }

  return `/api/images/${defaultType}/${filename}`;
}
