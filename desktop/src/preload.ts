import { contextBridge, ipcRenderer, type IpcRendererEvent } from 'electron'
import { CHANNELS, VERSION_ARGUMENT, type DesktopLanguage, type DesktopUpdate, type DictationProgress, type KanbanShiftDesktop } from './contract'

function listen<T>(channel: string, listener: (value: T) => void): () => void {
  const forward = (_event: IpcRendererEvent, value: T) => listener(value)
  ipcRenderer.on(channel, forward)
  return () => {
    ipcRenderer.off(channel, forward)
  }
}

const api: KanbanShiftDesktop = {
  platform: process.platform as 'win32' | 'darwin',
  version: process.argv.find((argument) => argument.startsWith(VERSION_ARGUMENT))?.slice(VERSION_ARGUMENT.length) ?? '',
  // Synchronous, because a page that loads again must not start in the language of the first load.
  initialLanguage: ipcRenderer.sendSync(CHANNELS.initialLanguage) as DesktopLanguage,
  getLanguage: () => ipcRenderer.invoke(CHANNELS.getLanguage),
  setLanguage: (language) => ipcRenderer.invoke(CHANNELS.setLanguage, language),
  getUpdate: () => ipcRenderer.invoke(CHANNELS.getUpdate),
  checkForUpdate: () => ipcRenderer.invoke(CHANNELS.checkForUpdate),
  installUpdate: () => ipcRenderer.invoke(CHANNELS.installUpdate),
  cancelUpdate: () => ipcRenderer.invoke(CHANNELS.cancelUpdate),
  getUpdateMode: () => ipcRenderer.invoke(CHANNELS.getUpdateMode),
  setUpdateMode: (mode) => ipcRenderer.invoke(CHANNELS.setUpdateMode, mode),
  onUpdate: (listener) => listen<DesktopUpdate>(CHANNELS.updateChanged, listener),
  notify: (note) => ipcRenderer.send(CHANNELS.notify, note),
  onOpenTicket: (listener) => listen<string>(CHANNELS.openTicket, listener),
  dictation: {
    getStatus: () => ipcRenderer.invoke(CHANNELS.getDictation),
    importModel: (sha256) => ipcRenderer.invoke(CHANNELS.importDictationModel, sha256),
    downloadModel: () => ipcRenderer.invoke(CHANNELS.downloadDictationModel),
    // Asked here, because the page cannot change what this script sees.
    openMicrophone: async () => (navigator.userActivation.isActive ? ipcRenderer.invoke(CHANNELS.openMicrophone) : 'click'),
    transcribe: (audio, language) => ipcRenderer.invoke(CHANNELS.transcribe, audio, language),
    cancel: () => ipcRenderer.invoke(CHANNELS.cancelDictation),
    onProgress: (listener) => listen<DictationProgress>(CHANNELS.dictationProgress, listener)
  }
}

contextBridge.exposeInMainWorld('kanbanshiftDesktop', api)
