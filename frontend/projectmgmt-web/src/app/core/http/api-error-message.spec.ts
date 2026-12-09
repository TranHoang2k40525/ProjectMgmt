import { describe, expect, it } from 'vitest';
import { apiErrorMessage } from './api-error-message';

describe('API error messages', () => {
  it.each([
    [{ error: { detail: 'File is too large' } }, 'File is too large'],
    [{ error: { error: 'Unsupported attachment' } }, 'Unsupported attachment'],
    [{ error: 'Upload failed' }, 'Upload failed'],
    [new Error('Network unavailable'), 'Network unavailable'],
    [null, 'Try again'],
    [{ message: 'Http failure response for an internal URL' }, 'Try again']
  ])('uses a useful message for %j', (error, expected) => {
    expect(apiErrorMessage(error, 'Try again')).toBe(expected);
  });
});
