/*
    eapo-devices - command-line front end to Equalizer APO's device registration.

    This program links source files of Equalizer APO (https://sourceforge.net/projects/equalizerapo/,
    Copyright (C) Jonas Thedering and contributors) and is therefore distributed under the same
    terms: the GNU General Public License, version 2 or (at your option) any later version.
    See eapo/License.txt. It is a separate program from the Overgain dashboard, which only runs it.

    Usage (enable/disable need administrator rights):
      eapo-devices status                 one line per device: <guid> TAB <in|out> TAB <0|1 installed>
      eapo-devices enable  <guid>...      attach Equalizer APO to these devices, restart the audio service
      eapo-devices disable <guid>...      detach from these devices, restart the audio service
      eapo-devices disable-all            detach from every device (used before removing the engine)
*/
#include "stdafx.h"

#include <cstdio>

#include "DeviceAPOInfo.h"
#include "helpers/RegistryHelper.h"
#include "helpers/ServiceHelper.h"

using namespace std;

static bool listed(const wstring& guid, int argc, wchar_t** argv)
{
	for (int i = 2; i < argc; i++)
		if (_wcsicmp(guid.c_str(), argv[i]) == 0)
			return true;
	return false;
}

int wmain(int argc, wchar_t** argv)
{
	const wstring cmd = argc >= 2 ? argv[1] : L"";
	const bool status = cmd == L"status", enable = cmd == L"enable", disable = cmd == L"disable", disableAll = cmd == L"disable-all";
	if (!status && !enable && !disable && !disableAll)
	{
		fwprintf(stderr, L"usage: eapo-devices status | enable <guid>... | disable <guid>... | disable-all\n");
		return 2;
	}

	CoInitializeEx(NULL, COINIT_APARTMENTTHREADED);
	try
	{
		bool changed = false;
		for (int input = 0; input <= 1; input++)
		{
			for (shared_ptr<AbstractAPOInfo>& info : DeviceAPOInfo::loadAllInfos(input == 1))
			{
				// Only real endpoints; skips the Voicemeeter pseudo devices the list is prefixed with.
				if (dynamic_cast<DeviceAPOInfo*>(info.get()) == NULL)
					continue;
				const wstring guid = info->getDeviceGuid();

				if (status)
					wprintf(L"%s\t%s\t%d\n", guid.c_str(), input ? L"in" : L"out", info->isInstalled() ? 1 : 0);
				else if (enable && listed(guid, argc, argv))
				{
					if (!info->isInstalled())
					{
						info->install();
						changed = true;
					}
					else if (info->canBeUpgraded() || info->hasChanges())
					{
						info->reinstall();
						changed = true;
					}
				}
				else if ((disableAll || (disable && listed(guid, argc, argv))) && info->isInstalled())
				{
					info->uninstall();
					changed = true;
				}
			}
		}

		// The audio engine reads the effect registration when it starts, so restart it instead of rebooting.
		if (changed)
			ServiceHelper::restartService(L"AudioSrv");
	}
	catch (RegistryException e)
	{
		fwprintf(stderr, L"registry: %s\n", e.getMessage().c_str());
		return 1;
	}
	catch (ServiceException e)
	{
		fwprintf(stderr, L"service: %s\n", e.getMessage().c_str());
		return 1;
	}
	return 0;
}
