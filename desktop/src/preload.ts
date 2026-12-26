import { contextBridge, ipcRenderer, type IpcRendererEvent } from 'electron'
import { CHANNELS, VERSION_ARGUMENT, type DesktopUpdate, type KanbanShiftDesktop } from './contract'

const api: KanbanShiftDesktop = {
  platform: process.platform as 'win32' | 'darwin',
  version: process.argv.find((argument) => argument.startsWith(VERSION_ARGUMENT))?.slice(VERSION_ARGUMENT.length) ?? '',
  getUpdate: () => ipcRenderer.invoke(CHANNELS.getUpdate),
  checkForUpdate: () => ipcRenderer.invoke(CHANNELS.checkForUpdate),
  installUpdate: () => ipcRenderer.invoke(CHANNELS.installUpdate),
  onUpdate: (listener) => {
    const forward = (_event: IpcRendererEvent, update: DesktopUpdate) => listener(update)
    ipcRenderer.on(CHANNELS.updateChanged, forward)
    return () => {
      ipcRenderer.off(CHANNELS.updateChanged, forward)
    }
  },
  notify: (note) => ipcRenderer.send(CHANNELS.notify, note)
}

contextBridge.exposeInMainWorld('kanbanshiftDesktop', api)
