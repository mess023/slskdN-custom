import api from './api';
import { urlBase } from '../config';

export const createPeerStreamTicket = async ({ username, filename, size }) => {
  const response = await api.post('/peer-streams/tickets', {
    username,
    filename,
    size,
  });
  return response.data || {};
};

export const buildPeerStreamUrl = (streamUrl) => {
  if (!streamUrl) return '';
  if (/^https?:\/\//i.test(streamUrl)) return streamUrl;
  return `${urlBase}${streamUrl}`;
};

// Shared by the search response card and the flat results table: picks the stream route and tooltip for a file.
export const getStreamAction = (response, file) => {
  const sourceProviders = Array.isArray(response?.sourceProviders) ? response.sourceProviders : [];
  const primarySource = response?.primarySource || 'scene';
  const fromSearch =
    (sourceProviders.includes('pod') || sourceProviders.includes('mesh')) &&
    Boolean(file?.contentId || response?.podContentRef?.contentId);
  if (!fromSearch) {
    return {
      fromSearch,
      tooltip: 'Preview the first selected audio file from this Soulseek peer. This manual stream is limited and does not save the file or start a batch download.',
    };
  }

  return {
    availability: primarySource === 'pod' ? 'Preferred' : 'Available',
    fromSearch,
    tooltip:
      primarySource === 'mesh'
        ? 'Stream this content-ID result from the mesh peer.'
        : 'Stream from Pod: {availability}.',
  };
};
