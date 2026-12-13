import SharedWithMe from './SharedWithMe';
import * as collectionsAPI from '../../lib/collections';
import * as identityAPI from '../../lib/identity';
import React from 'react';
import userEvent from '@testing-library/user-event';
import { render, screen, waitFor } from '@testing-library/react';
import { vi } from 'vitest';

vi.mock('../../lib/collections', () => ({
  getCollection: vi.fn(),
  getShareManifest: vi.fn(),
  getShares: vi.fn(),
}));

vi.mock('../../lib/identity', () => ({
  getContacts: vi.fn(),
}));

const shareToken = 'reusable-share-token';

describe('SharedWithMe', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    collectionsAPI.getShares.mockResolvedValue({
      data: [
        {
          allowDownload: true,
          allowStream: true,
          collectionId: 'collection-1',
          id: 'share-1',
          shareToken,
        },
      ],
    });
    collectionsAPI.getCollection.mockResolvedValue({
      data: {
        ownerUserId: 'owner-1',
        title: 'Shared Album',
        type: 'ShareList',
      },
    });
    collectionsAPI.getShareManifest.mockResolvedValue({
      data: {
        items: { contentId: 'bad-shape' },
        title: 'Shared Album',
      },
    });
    identityAPI.getContacts.mockResolvedValue({ data: [] });
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('renders a manifest with malformed items as an empty collection', async () => {
    const user = userEvent.setup();
    render(<SharedWithMe />);

    expect(await screen.findByText('Shared Album')).toBeInTheDocument();
    await user.click(screen.getByTestId('incoming-share-open'));

    await waitFor(() => expect(collectionsAPI.getShareManifest).toHaveBeenCalledWith('share-1'));
    expect(await screen.findByText('No items in this collection')).toBeInTheDocument();
  });

  it('lists manifest items without stream or backfill actions', async () => {
    const user = userEvent.setup();
    collectionsAPI.getShareManifest.mockResolvedValue({
      data: {
        items: [{ contentId: 'sha256:track', fileName: 'track.mp3', mediaKind: 'Audio' }],
        title: 'Shared Album',
      },
    });
    render(<SharedWithMe />);

    expect(await screen.findByText('Shared Album')).toBeInTheDocument();
    await user.click(screen.getByTestId('incoming-share-open'));

    expect(await screen.findByTestId('incoming-item-row-track')).toHaveTextContent('track.mp3');
    expect(screen.queryByTestId('incoming-stream-track')).not.toBeInTheDocument();
    expect(screen.queryByTestId('incoming-backfill')).not.toBeInTheDocument();
    expect(screen.queryByText('Download')).not.toBeInTheDocument();
  });

  it('shows manifest errors inside the dialog and retries the same request', async () => {
    const user = userEvent.setup();
    collectionsAPI.getShareManifest.mockRejectedValueOnce({
      response: {
        data: {
          detail: 'Manifest token expired',
          status: 403,
          title: 'Forbidden',
        },
      },
    });
    render(<SharedWithMe />);

    expect(await screen.findByText('Shared Album')).toBeInTheDocument();
    await user.click(screen.getByTestId('incoming-share-open'));
    expect(await screen.findByTestId('incoming-manifest-error'))
      .toHaveTextContent('Failed to load manifest');
    await user.click(screen.getByRole('button', { name: 'Retry Contents' }));

    expect(await screen.findByText('No items in this collection')).toBeInTheDocument();
    expect(collectionsAPI.getShareManifest).toHaveBeenCalledTimes(2);
  });

  it('does not claim there are no shares after a failed list request and can retry', async () => {
    const user = userEvent.setup();
    collectionsAPI.getShares.mockRejectedValueOnce({
      response: { data: { detail: 'Share list unavailable' } },
    });
    render(<SharedWithMe />);

    expect(await screen.findByText('Failed to load incoming shares')).toBeInTheDocument();
    expect(screen.queryByText('No shares yet')).not.toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Retry' }));

    expect(await screen.findByText('Shared Album')).toBeInTheDocument();
    expect(collectionsAPI.getShares).toHaveBeenCalledTimes(2);
  });
});
