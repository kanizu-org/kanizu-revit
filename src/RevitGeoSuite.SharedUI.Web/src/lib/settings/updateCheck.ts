// Settings' Check now: what the host's update check found, as the lines and tone the card shows.
import type { UpdatesCheckResponse } from '$lib/bridge/contracts.generated'
import { format } from '$lib/shell/nav'
import type { Tone } from '$lib/kit'

type Translate = (key: string, fallback: string) => string

export interface UpdateMessage {
  tone: Tone
  lines: string[]
}

/** `result` is null when the host could not answer at all. */
export function updateMessage(result: UpdatesCheckResponse | null, t: Translate): UpdateMessage {
  const failed = { tone: 'warning' as const, lines: [t('Update.CheckFailed', 'Could not check for updates.')] }
  if (!result) return failed
  const { currentVersion: current, latestVersion: latest, releasesUrl: url, revitYear } = result
  const offered = t('Settings.Updates.Offered', 'Revit asks in its update dialog whether to install it.')
  switch (result.status) {
    case 'upToDate':
      return { tone: 'success', lines: [format(t('Update.UpToDate', 'Kanizu Revit {0} is the latest version.'), current)] }
    case 'available':
      return { tone: 'info', lines: [format(t('Update.Available', 'Kanizu Revit {0} is available (you have {1}).'), latest, current), offered] }
    case 'ready':
      return { tone: 'info', lines: [format(t('Update.Downloaded', 'Kanizu Revit {0} is downloaded and ready (you have {1}).'), latest, current), offered] }
    case 'pending':
      return { tone: 'info', lines: [format(t('Update.Pending', 'Kanizu Revit {0} will be installed when Revit closes.'), latest)] }
    case 'noInstallerForYear':
      return { tone: 'neutral', lines: [format(t('Update.NoInstallerForYear', 'Kanizu Revit {0} has no installer for Revit {1} yet.'), latest, revitYear)] }
    case 'busy':
      return { tone: 'neutral', lines: [t('Update.Busy', 'Kanizu Revit is already checking for or downloading an update.')] }
    case 'devBuild':
      return { tone: 'neutral', lines: [t('Update.DevBuild', 'This is a development build without a release version, so it does not check for updates.')] }
    case 'noReleaseKey':
      return { tone: 'warning', lines: [format(t('Update.NoReleaseKey', 'This build has no release signing key, so it cannot check or install updates. Download the installer from {0}.'), url)] }
    default:
      return { tone: 'warning', lines: [...failed.lines, format(t('Update.CheckFailedDetail', 'Check the internet connection, or open the releases page: {0}'), url)] }
  }
}
