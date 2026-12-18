import { useCallback, useEffect, useState } from 'react';
import { MovieVersion } from 'Movie/Movie';
import translate from 'Utilities/String/translate';

export interface MovieVersionSet {
  id: number;
  name: string;
  revision: number;
  versions: MovieVersion[];
}

export interface VersionSetChange {
  movieId: number;
  added: MovieVersion[];
  skipped: MovieVersion[];
}

export async function versionSetRequest<T = void>(
  method: string,
  path = '',
  body?: object,
  signal?: AbortSignal
): Promise<T> {
  const response = await fetch(
    `${window.Radarr.apiRoot}/movieversionset${path}`,
    {
      method,
      signal,
      headers: {
        'X-Api-Key': window.Radarr.apiKey,
        'Content-Type': 'application/json',
      },
      body: body ? JSON.stringify(body) : undefined,
    }
  );

  if (!response.ok) {
    const error = await response.json().catch(() => null);
    throw new Error(
      error?.[0]?.errorMessage ??
        error?.message ??
        translate('VersionSetRequestFailed')
    );
  }

  const text = await response.text();
  return (text ? JSON.parse(text) : undefined) as T;
}

function useVersionSets() {
  const [sets, setSets] = useState<MovieVersionSet[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState('');
  const [refresh, setRefresh] = useState(0);

  const reload = useCallback(() => setRefresh((current) => current + 1), []);

  useEffect(() => {
    const controller = new AbortController();
    setLoading(true);
    setError('');
    versionSetRequest<MovieVersionSet[]>(
      'GET',
      '',
      undefined,
      controller.signal
    )
      .then((items) => {
        if (!controller.signal.aborted) {
          setSets(items);
        }
      })
      .catch((e) => {
        if (!controller.signal.aborted) {
          setError(e.message);
        }
      })
      .finally(() => {
        if (!controller.signal.aborted) {
          setLoading(false);
        }
      });
    return () => controller.abort();
  }, [refresh]);

  return { sets, loading, error, reload };
}

export default useVersionSets;
