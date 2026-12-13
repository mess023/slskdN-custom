// <copyright file="Response.test.jsx" company="slskdN Team">
// Copyright (c) slskdN Team. All rights reserved.
// </copyright>

import Response, { buildDownloadRequestFiles, buildSearchItemActionPath, openSearchItemStream } from './Response';
import api from '../../lib/api';
import { buildPeerStreamUrl, createPeerStreamTicket } from '../../lib/streaming';
import React from 'react';
import { MemoryRouter } from 'react-router-dom';
import { toast } from 'react-toastify';
import userEvent from '@testing-library/user-event';
import { render, screen, waitFor } from '@testing-library/react';

vi.mock('../../lib/streaming', async (importOriginal) => ({
  ...(await importOriginal()),
  createPeerStreamTicket: vi.fn(),
}));

vi.mock('../../config', async (importOriginal) => ({
  ...(await importOriginal()),
  urlBase: '/slskd',
}));

describe('Search Response action routes', () => {
  it('encodes search and item identifiers per route segment', () => {
    expect(
      buildSearchItemActionPath('search/with?intent', '0:1/2', 'download'),
    ).toBe('/searches/search%2Fwith%3Fintent/items/0%3A1%2F2/download');
  });

  it('encodes the selected destination for bridged downloads', () => {
    expect(
      buildSearchItemActionPath(
        'search-id',
        '0:1',
        'download',
        '/downloads/Music & Audio',
      ),
    ).toBe(
      '/searches/search-id/items/0%3A1/download?destination=%2Fdownloads%2FMusic%20%26%20Audio',
    );
  });

  it('retains the originating search context on queued files', () => {
    expect(buildDownloadRequestFiles([
      { filename: 'album/song.flac', size: 4096, bitRate: 320 },
    ], 'search-7', 'artist album')).toEqual([
      {
        filename: 'album/song.flac',
        size: 4096,
        bitRate: 320,
        sampleRate: undefined,
        bitDepth: undefined,
        length: undefined,
        searchId: 'search-7',
        searchText: 'artist album',
      },
    ]);
  });
});

describe('Peer stream URLs', () => {
  it('roots relative peer stream URLs at the configured app base', () => {
    expect(buildPeerStreamUrl('/api/v0/peer-streams/ticket-1')).toContain(
      '/api/v0/peer-streams/ticket-1',
    );
  });

  it('opens a relative search item stream URL under the configured app base', async () => {
    const post = vi.spyOn(api, 'post').mockResolvedValue({
      data: { stream_url: '/api/v0/streams/content-1?ticket=ticket-1' },
    });
    const open = vi.spyOn(window, 'open').mockReturnValue(null);
    try {
      await openSearchItemStream('search-1', { filename: 'pod/track.flac', username: 'carol' });

      expect(post).toHaveBeenCalledWith(
        '/searches/search-1/items/key/stream',
        { filename: 'pod/track.flac', username: 'carol' },
      );
      expect(open).toHaveBeenCalledWith(
        '/slskd/api/v0/streams/content-1?ticket=ticket-1',
        '_blank',
        'noopener',
      );
    } finally {
      post.mockRestore();
      open.mockRestore();
    }
  });
});

describe('Search Response actions', () => {
  it('explains why download is disabled before files are selected', async () => {
    const user = userEvent.setup();
    render(
      <MemoryRouter>
        <Response
          response={{
            files: [],
            hasFreeUploadSlot: true,
            lockedFiles: [],
            username: 'alice',
          }}
          searchId="search-1"
        />
      </MemoryRouter>,
    );

    const download = screen.getByRole('button', { name: 'Download selected files' });
    expect(download).toBeDisabled();
    await user.hover(download.parentElement);

    expect(await screen.findByText(
      'Select one or more files before starting a peer download.',
    )).toBeInTheDocument();
  });

  it('shows the Stream action without any player preference and opens a peer stream', async () => {
    const user = userEvent.setup();
    localStorage.setItem(
      'slskdn:experience-preferences:v1',
      JSON.stringify({ playerVisible: false }),
    );
    createPeerStreamTicket.mockResolvedValue({ streamUrl: 'https://peer.example/api/v0/peer-streams/ticket-1' });
    const open = vi.spyOn(window, 'open').mockReturnValue(null);
    try {
      render(
        <MemoryRouter>
          <Response
            playerVisible={false}
            response={{
              files: [{ filename: 'Music\\Artist\\song.flac', size: 4096 }],
              hasFreeUploadSlot: true,
              lockedFiles: [],
              username: 'alice',
            }}
            searchId="search-1"
          />
        </MemoryRouter>,
      );

      const stream = screen.getByRole('button', { name: 'Stream' });
      expect(stream).toBeDisabled();
      await user.click(screen.getByRole('checkbox', { name: /song\.flac/ }));
      expect(stream).toBeEnabled();
      await user.click(stream);

      await waitFor(() => expect(open).toHaveBeenCalledWith(
        'https://peer.example/api/v0/peer-streams/ticket-1',
        '_blank',
        'noopener',
      ));
      expect(createPeerStreamTicket).toHaveBeenCalledWith({
        filename: 'Music\\Artist\\song.flac',
        size: 4096,
        username: 'alice',
      });
    } finally {
      open.mockRestore();
      localStorage.clear();
    }
  });

  // SearchDetail sorts and filters responses on the client, so this card's position on screen is not its
  // server position. The request must identify the file by username + full filename, not by an index.
  const bridgedResponse = {
    files: [
      { contentId: 'content-1', filename: 'Pod\\Album\\01.flac', size: 10 },
      { contentId: 'content-2', filename: 'Pod\\Album\\02.flac', size: 20 },
    ],
    hasFreeUploadSlot: true,
    lockedFiles: [],
    primarySource: 'pod',
    sourceProviders: ['pod'],
    username: 'carol',
  };

  const renderBridged = () => render(
    <MemoryRouter>
      <Response
        destination="/downloads"
        response={bridgedResponse}
        searchId="search-1"
      />
    </MemoryRouter>,
  );

  it('downloads a bridged file by its key, not by a client row index', async () => {
    const user = userEvent.setup();
    const post = vi.spyOn(api, 'post').mockResolvedValue({ data: {} });
    try {
      renderBridged();
      await user.click(screen.getByRole('checkbox', { name: /02\.flac/ }));
      await user.click(screen.getByRole('button', { name: 'Download' }));

      await waitFor(() => expect(post).toHaveBeenCalledTimes(1));
      expect(post).toHaveBeenCalledWith(
        '/searches/search-1/items/key/download?destination=%2Fdownloads',
        { filename: 'Pod\\Album\\02.flac', username: 'carol' },
      );
    } finally {
      post.mockRestore();
    }
  });

  it('refuses a bridged selection of only locked files without sending a request', async () => {
    const user = userEvent.setup();
    const post = vi.spyOn(api, 'post').mockResolvedValue({ data: {} });
    const error = vi.spyOn(toast, 'error').mockReturnValue(undefined);
    try {
      render(
        <MemoryRouter>
          <Response
            response={{ ...bridgedResponse, files: [], lockedFiles: [{ filename: 'Pod\\Locked\\01.flac', size: 5 }] }}
            searchId="search-1"
          />
        </MemoryRouter>,
      );
      await user.click(screen.getByRole('checkbox', { name: /Locked\\01\.flac/ }));
      await user.click(screen.getByRole('button', { name: 'Download' }));

      await waitFor(() => expect(error).toHaveBeenCalledWith('Locked files cannot be downloaded (1 skipped)'));
      expect(post).not.toHaveBeenCalled();
    } finally {
      post.mockRestore();
      error.mockRestore();
    }
  });

  it('streams a pod file by its key, not by a client row index', async () => {
    const user = userEvent.setup();
    const post = vi.spyOn(api, 'post').mockResolvedValue({
      data: { stream_url: '/api/v0/streams/content-2?ticket=ticket-2' },
    });
    const open = vi.spyOn(window, 'open').mockReturnValue(null);
    try {
      renderBridged();
      await user.click(screen.getByRole('checkbox', { name: /02\.flac/ }));
      await user.click(screen.getByRole('button', { name: 'Stream' }));

      await waitFor(() => expect(open).toHaveBeenCalledWith(
        '/slskd/api/v0/streams/content-2?ticket=ticket-2',
        '_blank',
        'noopener',
      ));
      expect(post).toHaveBeenCalledWith(
        '/searches/search-1/items/key/stream',
        { filename: 'Pod\\Album\\02.flac', username: 'carol' },
      );
    } finally {
      post.mockRestore();
      open.mockRestore();
    }
  });
});
