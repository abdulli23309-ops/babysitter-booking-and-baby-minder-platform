// Error normalization helpers - Phase F1
export const ERROR_TYPES = {
  NETWORK_ERROR: 'NETWORK_ERROR',
  SERVER_ERROR: 'SERVER_ERROR',
  VALIDATION_ERROR: 'VALIDATION_ERROR',
  CONFLICT_ERROR: 'CONFLICT_ERROR',
  UNAUTHORIZED: 'UNAUTHORIZED',
  UNKNOWN_ERROR: 'UNKNOWN_ERROR',
};

export function normalizeApiError(error) {
  if (!error) {
    return {
      message: 'An unknown error occurred.',
      status: null,
      type: ERROR_TYPES.UNKNOWN_ERROR,
      originalError: null,
      data: null,
    };
  }

  const response = error.response || (error.status && error.data ? error : null);
  const status = response?.status || error.status || null;
  const data = response?.data || error.data || null;
  let type = ERROR_TYPES.UNKNOWN_ERROR;
  let message = error.message || 'An error occurred';

  if (!response && !status) {
    type = ERROR_TYPES.NETWORK_ERROR;
    message = 'Network error. Please check your connection.';
  } else if (status === 401 || status === 403) {
    type = ERROR_TYPES.UNAUTHORIZED;
    message = 'Session expired or unauthorized. Please log in again.';
  } else if (status === 400 || status === 422) {
    type = ERROR_TYPES.VALIDATION_ERROR;
    if (typeof data === 'string') {
      message = data;
    } else if (data && typeof data === 'object' && data.ModelState) {
      const msErrors = Object.values(data.ModelState).flat().filter(Boolean);
      message = msErrors.length > 0 ? msErrors.join(' ') : (data.message || data.Message || 'Invalid request.');
    } else if (data && typeof data === 'object') {
      message = data.message || data.Message || 'Invalid request.';
    } else {
      message = 'Invalid request.';
    }
  } else if (status === 409) {
    type = ERROR_TYPES.CONFLICT_ERROR;
    if (typeof data === 'string') {
      message = data;
    } else if (data && typeof data === 'object') {
      message = data.message || data.Message || 'A scheduling conflict occurred.';
    } else {
      message = 'A scheduling conflict occurred.';
    }
  } else if (status === 503) {
    type = ERROR_TYPES.SERVER_ERROR;
    message = typeof data === 'string' ? data : (data?.message || data?.Message || 'Service temporarily unavailable.');
  } else if (status >= 500) {
    type = ERROR_TYPES.SERVER_ERROR;
    message = (typeof data === 'string' && data.length < 200)
      ? data
      : (data?.message || data?.Message || 'Internal server error. Please try again later.');
  } else if (data?.message || data?.Message) {
    message = data.message || data.Message;
  }

  if (typeof message !== 'string') {
    message = String(message || 'An error occurred.');
  }

  return {
    message,
    status,
    type,
    data,
    response,
    originalError: error,
  };
}

export function normalizeFetchError(error, response) {
  const status = response?.status || null;
  let type = ERROR_TYPES.UNKNOWN_ERROR;
  let message = error?.message || 'An error occurred';

  if (!response) {
    type = ERROR_TYPES.NETWORK_ERROR;
    message = 'Network error. Please check your connection.';
  } else if (status === 401 || status === 403) {
    type = ERROR_TYPES.UNAUTHORIZED;
    message = 'Session expired or unauthorized.';
  } else if (status >= 500) {
    type = ERROR_TYPES.SERVER_ERROR;
    message = 'Server error occurred.';
  }

  if (typeof message !== 'string') {
    message = String(message || 'An error occurred.');
  }

  return { message, status, type, originalError: error };
}
