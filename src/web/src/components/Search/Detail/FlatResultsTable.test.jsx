import FlatResultsTable, { flattenResponses, sortRows } from './FlatResultsTable';
import api from '../../../lib/api';
import { createPeerStreamTicket } from '../../../lib/streaming';
import * as transfers from '../../../lib/transfers';
import { formatAttributes, formatSeconds } from '../../../lib/util';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import React from 'react';
import { MemoryRouter } from 'react-router-dom';

vi.mock('../../../lib/api', () => ({ default: { post: vi.fn(async () => ({})) } }));
vi.mock('../../../lib/transfers', () => ({ download: vi.fn(async () => ({})) }));
vi.mock('../../../lib/streaming', async (importOriginal) => ({
  ...(await importOriginal()),
  createPeerStreamTicket: vi.fn(),
}));

const responses = [
  {
    files: [
      { bitRate: 320, filename: 'C:\\music\\album\\small.mp3', length: 278, size: 100 },
      { bitDepth: 16, filename: 'C:\\music\\album\\big.flac', length: 278, sampleRate: 44_100, size: 300 },
    ],
    hasFreeUploadSlot: true,
    lockedFiles: [],
    queueLength: 0,
    uploadSpeed: 2_048,
    username: 'alice',
  },
  {
    files: [{ bitRate: 192, filename: '/share/medium.mp3', size: 200 }],
    hasFreeUploadSlot: false,
    lockedFiles: [{ filename: '/share/locked.mp3', size: 50 }],
    queueLength: 7,
    uploadSpeed: 0,
    username: 'bob',
  },
];

const renderTable = (props = {}) =>
  render(
    <MemoryRouter>
      <FlatResultsTable
        destination="/downloads"
        rows={flattenResponses(responses)}
        searchId="search-1"
        searchText="album"
        {...props}
      />
    </MemoryRouter>,
  );

const bodyRows = () => screen.getAllByRole('row').slice(1).filter((row) => !row.classList.contains('search-flat-spacer'));
const fileNames = () => bodyRows().map((row) => within(row).getAllByRole('cell')[5].textContent);

describe('FlatResultsTable', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    localStorage.clear();
  });

  it('flattens every file and locked file into one row each', () => {
    const rows = flattenResponses(responses);
    expect(rows).toHaveLength(4);
    expect(rows.filter((row) => row.locked)).toHaveLength(1);
    expect(rows[0]).toMatchObject({ directory: 'C:\\music\\album', free: -1, name: 'small.mp3', username: 'alice' });
    expect(rows[2]).toMatchObject({ free: 7, name: 'medium.mp3', username: 'bob' });
  });

  it('sorts by size descending by default and flips when the header is clicked', () => {
    renderTable();
    expect(fileNames()).toEqual(['big.flac', 'medium.mp3', 'small.mp3', 'locked.mp3']);
    expect(screen.getByRole('columnheader', { name: 'Size' })).toHaveAttribute('aria-sort', 'descending');

    fireEvent.click(screen.getByRole('columnheader', { name: 'Size' }));
    expect(fileNames()).toEqual(['locked.mp3', 'small.mp3', 'medium.mp3', 'big.flac']);
    expect(JSON.parse(localStorage.getItem('slskd-search-flat-sort'))).toEqual({ column: 'size', direction: 'ascending' });

    fireEvent.click(screen.getByRole('columnheader', { name: 'User' }));
    expect(fileNames()).toEqual(['big.flac', 'small.mp3', 'locked.mp3', 'medium.mp3']);
  });

  it('ranks lossless above lossy when sorting by attributes', () => {
    const rows = flattenResponses(responses);
    expect(sortRows(rows, { column: 'quality', direction: 'descending' })[0].name).toBe('big.flac');
  });

  it('shows SoulseekQt style columns: free slot, speed in K/s, exact bytes and attributes', () => {
    renderTable();
    const [big, medium] = bodyRows();
    const cells = (row) => within(row).getAllByRole('cell').map((cell) => cell.textContent);
    expect(cells(big).slice(1)).toEqual(['alice', 'Yes', '2', 'C:\\music\\album', 'big.flac', '300', `${formatAttributes(responses[0].files[1])}, ${formatSeconds(278)}`]);
    expect(cells(medium).slice(1)).toEqual(['bob', '7', '', '/share', 'medium.mp3', '200', '192 Kbps']);
    expect(within(big).getAllByRole('cell')[6]).toHaveAttribute('title', '300 B');
  });

  it('downloads the selection grouped per peer', async () => {
    renderTable();
    fireEvent.click(screen.getByLabelText('Select C:\\music\\album\\big.flac'));
    fireEvent.click(screen.getByLabelText('Select /share/medium.mp3'));
    fireEvent.click(screen.getByLabelText('Select /share/locked.mp3'));
    expect(screen.getByText('Files selected: 3')).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: 'Download selected files' }));

    await waitFor(() => expect(transfers.download).toHaveBeenCalledTimes(2));
    expect(transfers.download).toHaveBeenCalledWith(expect.objectContaining({
      destination: '/downloads',
      files: [expect.objectContaining({ filename: 'C:\\music\\album\\big.flac', searchId: 'search-1' })],
      username: 'alice',
    }));
    expect(transfers.download).toHaveBeenCalledWith(expect.objectContaining({
      files: [
        expect.objectContaining({ filename: '/share/medium.mp3' }),
        expect.objectContaining({ filename: '/share/locked.mp3' }),
      ],
      username: 'bob',
    }));
    expect(api.post).not.toHaveBeenCalled();
  });

  it('routes bridged results through the search item action endpoint', async () => {
    const bridged = [{ ...responses[1], sourceProviders: ['pod'] }];
    renderTable({ rows: flattenResponses(bridged) });
    fireEvent.click(screen.getByLabelText('Select all files'));
    fireEvent.click(screen.getByRole('button', { name: 'Download selected files' }));

    await waitFor(() => expect(api.post).toHaveBeenCalledTimes(1));
    expect(api.post).toHaveBeenCalledWith(
      '/searches/search-1/items/key/download?destination=%2Fdownloads',
      { filename: '/share/medium.mp3', username: 'bob' },
    );
    expect(api.post).not.toHaveBeenCalledWith(expect.anything(), expect.objectContaining({ filename: '/share/locked.mp3' }));
    expect(transfers.download).not.toHaveBeenCalled();
  });

  // The client reorders responses (SearchDetail sort/filter) and rows (column sort), so a row's position
  // says nothing about the server's order. The request must carry the file's username + full filename.
  const serverOrder = [
    {
      files: [
        { contentId: 'content-a1', filename: '/pod/dave/first.flac', size: 10 },
        { contentId: 'content-a2', filename: '/pod/dave/second.flac', size: 20 },
      ],
      lockedFiles: [],
      primarySource: 'pod',
      sourceProviders: ['pod'],
      username: 'dave',
    },
    {
      files: [
        { contentId: 'content-b1', filename: '/mesh/erin/one.flac', size: 30 },
        { contentId: 'content-b2', filename: '/mesh/erin/two.flac', size: 5 },
      ],
      lockedFiles: [{ filename: '/mesh/erin/locked.flac', size: 1 }],
      primarySource: 'mesh',
      sourceProviders: ['mesh'],
      username: 'erin',
    },
  ];
  const clientOrder = () => flattenResponses([serverOrder[1], serverOrder[0]]);

  it('streams the selected pod/mesh file by its key after sorting', async () => {
    api.post.mockResolvedValueOnce({ data: { stream_url: 'https://node.example/mesh-streams/ticket-3' } });
    const open = vi.spyOn(window, 'open').mockReturnValue(null);
    try {
      renderTable({ rows: clientOrder() });
      fireEvent.click(screen.getByRole('columnheader', { name: 'Size' }));
      expect(fileNames()).toEqual(['locked.flac', 'two.flac', 'first.flac', 'second.flac', 'one.flac']);

      fireEvent.click(screen.getByLabelText('Select /pod/dave/second.flac'));
      fireEvent.click(screen.getByRole('button', { name: 'Stream' }));

      await waitFor(() => expect(open).toHaveBeenCalledWith('https://node.example/mesh-streams/ticket-3', '_blank', 'noopener'));
      expect(api.post).toHaveBeenCalledTimes(1);
      expect(api.post).toHaveBeenCalledWith(
        '/searches/search-1/items/key/stream',
        { filename: '/pod/dave/second.flac', username: 'dave' },
      );
    } finally {
      open.mockRestore();
    }
  });

  it('downloads bridged files by their key after sorting and skips locked files', async () => {
    renderTable({ rows: clientOrder() });
    fireEvent.click(screen.getByRole('columnheader', { name: 'File' }));
    expect(fileNames()).toEqual(['first.flac', 'locked.flac', 'one.flac', 'second.flac', 'two.flac']);

    fireEvent.click(screen.getByLabelText('Select /mesh/erin/two.flac'));
    fireEvent.click(screen.getByLabelText('Select /mesh/erin/locked.flac'));
    fireEvent.click(screen.getByLabelText('Select /pod/dave/first.flac'));
    fireEvent.click(screen.getByRole('button', { name: 'Download selected files' }));

    await waitFor(() => expect(api.post).toHaveBeenCalledTimes(2));
    expect(api.post).toHaveBeenCalledWith(
      '/searches/search-1/items/key/download?destination=%2Fdownloads',
      { filename: '/mesh/erin/two.flac', username: 'erin' },
    );
    expect(api.post).toHaveBeenCalledWith(
      '/searches/search-1/items/key/download?destination=%2Fdownloads',
      { filename: '/pod/dave/first.flac', username: 'dave' },
    );
    expect(transfers.download).not.toHaveBeenCalled();
  });

  it('refuses a bridged selection of only locked files without sending a request', async () => {
    renderTable({ rows: clientOrder() });
    fireEvent.click(screen.getByLabelText('Select /mesh/erin/locked.flac'));
    fireEvent.click(screen.getByRole('button', { name: 'Download selected files' }));

    expect(await screen.findByText(/Locked files cannot be downloaded \(1 skipped\)/)).toBeInTheDocument();
    expect(api.post).not.toHaveBeenCalled();
    expect(transfers.download).not.toHaveBeenCalled();
  });

  it('streams the selected file from its peer in a new tab', async () => {
    createPeerStreamTicket.mockResolvedValue({ streamUrl: 'https://peer.example/api/v0/peer-streams/ticket-1' });
    const open = vi.spyOn(window, 'open').mockReturnValue(null);
    try {
      renderTable();
      expect(screen.getByRole('button', { name: 'Stream' })).toBeDisabled();

      fireEvent.click(screen.getByLabelText('Select /share/medium.mp3'));
      const stream = screen.getByRole('button', { name: 'Stream' });
      expect(stream).toBeEnabled();
      fireEvent.click(stream);

      await waitFor(() => expect(open).toHaveBeenCalledWith(
        'https://peer.example/api/v0/peer-streams/ticket-1',
        '_blank',
        'noopener',
      ));
      expect(createPeerStreamTicket).toHaveBeenCalledWith({ filename: '/share/medium.mp3', size: 200, username: 'bob' });
      expect(api.post).not.toHaveBeenCalled();
    } finally {
      open.mockRestore();
    }
  });

  it('disables Stream for a locked file', () => {
    renderTable();
    fireEvent.click(screen.getByLabelText('Select /share/locked.mp3'));
    expect(screen.getByRole('button', { name: 'Stream' })).toBeDisabled();
  });

  it('streams a pod result through the search item stream endpoint', async () => {
    const pod = [{
      files: [{ contentId: 'content-1', filename: '/pod/track.flac', size: 10 }],
      lockedFiles: [],
      primarySource: 'pod',
      sourceProviders: ['pod'],
      username: 'carol',
    }];
    api.post.mockResolvedValueOnce({ data: { stream_url: 'https://node.example/mesh-streams/ticket-2' } });
    const open = vi.spyOn(window, 'open').mockReturnValue(null);
    try {
      renderTable({ rows: flattenResponses(pod) });
      fireEvent.click(screen.getByLabelText('Select /pod/track.flac'));
      fireEvent.click(screen.getByRole('button', { name: 'Stream' }));

      await waitFor(() => expect(open).toHaveBeenCalledWith(
        'https://node.example/mesh-streams/ticket-2',
        '_blank',
        'noopener',
      ));
      expect(api.post).toHaveBeenCalledWith('/searches/search-1/items/key/stream', { filename: '/pod/track.flac', username: 'carol' });
      expect(createPeerStreamTicket).not.toHaveBeenCalled();
    } finally {
      open.mockRestore();
    }
  });

  it('selects a range with shift-click', () => {
    renderTable();
    fireEvent.click(screen.getByLabelText('Select C:\\music\\album\\big.flac'));
    fireEvent.click(screen.getByLabelText('Select C:\\music\\album\\small.mp3'), { shiftKey: true });
    expect(screen.getByText('Files selected: 3')).toBeInTheDocument();
  });
});
