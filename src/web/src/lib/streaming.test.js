// <copyright file="streaming.test.js" company="slskdN Team">
// Copyright (c) slskdN Team. All rights reserved.
// </copyright>

import api from './api';
import * as streaming from './streaming';

vi.mock('./api', () => ({
  __esModule: true,
  default: {
    get: vi.fn(),
    post: vi.fn(),
  },
}));

describe('streaming', () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('requests a peer stream ticket for the selected search result file', async () => {
    api.post.mockResolvedValue({ data: { streamUrl: '/api/v0/peer-streams/ticket-1' } });

    const result = await streaming.createPeerStreamTicket({
      filename: 'Music\\song.flac',
      size: 4096,
      username: 'alice',
    });

    expect(result).toEqual({ streamUrl: '/api/v0/peer-streams/ticket-1' });
    expect(api.post).toHaveBeenCalledWith('/peer-streams/tickets', {
      filename: 'Music\\song.flac',
      size: 4096,
      username: 'alice',
    });
  });

  it('keeps absolute peer stream URLs and roots relative ones at the app base', () => {
    expect(streaming.buildPeerStreamUrl('https://peer.example/s/1')).toBe('https://peer.example/s/1');
    expect(streaming.buildPeerStreamUrl('/api/v0/peer-streams/ticket-1')).toMatch(/\/api\/v0\/peer-streams\/ticket-1$/);
    expect(streaming.buildPeerStreamUrl('')).toBe('');
  });

  it('streams pod and mesh content-ID results through the search action and everything else from the peer', () => {
    const file = { contentId: 'content-1' };
    expect(streaming.getStreamAction({ sourceProviders: ['pod'], primarySource: 'pod' }, file))
      .toMatchObject({ availability: 'Preferred', fromSearch: true, tooltip: 'Stream from Pod: {availability}.' });
    expect(streaming.getStreamAction({ sourceProviders: ['mesh'], primarySource: 'mesh' }, file))
      .toMatchObject({ fromSearch: true, tooltip: 'Stream this content-ID result from the mesh peer.' });
    expect(streaming.getStreamAction({ sourceProviders: ['pod'] }, {}).fromSearch).toBe(false);
    expect(streaming.getStreamAction({}, file).fromSearch).toBe(false);
    expect(streaming.getStreamAction(undefined, undefined).fromSearch).toBe(false);
  });
});
