import { useState } from 'react';
import { getAvatarUrl, getInitials } from '../../utils/imageUtils';

/**
 * Universal UserAvatar Component — Phase F-UI-11.
 * Loads backend user images through getAvatarUrl.
 * Provides an Iron-Clad Fallback to the account holder's initials on --color-primary-tint / --color-primary
 * whenever the image is missing, stock/default, 404s, or fails to load.
 */
export default function UserAvatar({
  src,
  name = 'User',
  size = 44,
  shape = 'circle', // 'circle' | 'rounded'
  type = 'Parents',
  className = '',
  style = {},
  alt,
}) {
  const [failedUrl, setFailedUrl] = useState(null);

  const initials = getInitials(name, 'U');
  const resolvedUrl = getAvatarUrl(src, type);
  const imageUrl = resolvedUrl && failedUrl !== resolvedUrl ? resolvedUrl : null;
  const borderRadius = shape === 'circle' ? '50%' : '16px';
  const fontSize = typeof size === 'number'
    ? Math.max(11, Math.round(size * (initials.length > 1 ? 0.36 : 0.42)))
    : '14px';

  if (!imageUrl) {
    return (
      <div
        className={className}
        style={{
          width: size,
          height: size,
          minWidth: size,
          minHeight: size,
          borderRadius,
          background: 'var(--color-primary-tint)',
          color: 'var(--color-primary)',
          fontWeight: 700,
          fontSize,
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'center',
          userSelect: 'none',
          boxSizing: 'border-box',
          letterSpacing: '0.02em',
          ...style,
        }}
        aria-label={alt || name}
      >
        {initials}
      </div>
    );
  }

  return (
    <img
      src={imageUrl}
      alt={alt || name}
      className={className}
      onError={() => setFailedUrl(resolvedUrl)}
      style={{
        width: size,
        height: size,
        minWidth: size,
        minHeight: size,
        borderRadius,
        objectFit: 'cover',
        display: 'block',
        ...style,
      }}
    />
  );
}
