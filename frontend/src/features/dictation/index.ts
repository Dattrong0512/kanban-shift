export { DictationControl, type DictationControlProps } from './DictationControl'
export {
  DICTATION_MAX_SECONDS,
  DICTATION_MODEL_BYTES,
  DICTATION_MODEL_SIZE_MB,
  DICTATION_SAMPLE_RATE,
  getDesktopDictation,
  isValidSha256,
  normalizeSha256,
  supportsModelDownload,
  type DesktopDictation,
  type DictationProgress,
  type DictationResult,
  type DictationSetup,
  type DictationStatus,
  type MicrophoneAccess,
} from './dictationContract'
export {
  MAX_PCM_SAMPLES,
  WAVEFORM_BAR_COUNT,
  computeRmsLevel,
  downmixToMono,
  encodePcm16Mono16k,
  levelToStep,
} from './pcm'
