import { contextBridge, ipcRenderer, type IpcRendererEvent } from 'electron'
import { CHANNELS, VERSION_ARGUMENT, type DesktopUpdate, type KanbanShiftDesktop } from './contract'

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
  getUpdate: () => ipcRenderer.invoke(CHANNELS.getUpdate),
  checkForUpdate: () => ipcRenderer.invoke(CHANNELS.checkForUpdate),
  installUpdate: () => ipcRenderer.invoke(CHANNELS.installUpdate),
  cancelUpdate: () => ipcRenderer.invoke(CHANNELS.cancelUpdate),
  getUpdateMode: () => ipcRenderer.invoke(CHANNELS.getUpdateMode),
  setUpdateMode: (mode) => ipcRenderer.invoke(CHANNELS.setUpdateMode, mode),
  onUpdate: (listener) => listen<DesktopUpdate>(CHANNELS.updateChanged, listener),
  notify: (note) => ipcRenderer.send(CHANNELS.notify, note),
  onOpenTicket: (listener) => listen<string>(CHANNELS.openTicket, listener)
}

contextBridge.exposeInMainWorld('kanbanshiftDesktop', api)
