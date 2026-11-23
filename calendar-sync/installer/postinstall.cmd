@echo off
rem KLD Calendar Sync - post-install configuration. Run by the MSI (deferred, as LocalSystem).
rem   %1 = SID of the user who ran the installer (MSI property UserSID)
setlocal
set "SID=%~1"
set "SVC=KldCalendarSync"
set "DATA=%ProgramData%\KldCalendarSync"
if not exist "%DATA%" mkdir "%DATA%"
if not exist "%DATA%\logs" mkdir "%DATA%\logs"
if not exist "%DATA%\claude" mkdir "%DATA%\claude"
if not exist "%DATA%\work" mkdir "%DATA%\work"

rem Data folder: SYSTEM + Administrators full control, the installing user Modify. Nobody else.
rem Protect the folder itself (inheritable ACEs only on the folder), then make everything below inherit from it.
rem (Do NOT use /inheritance:r with /T: files that only had inherited ACEs would end up with an empty ACL.)
icacls "%DATA%" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F *%SID%:(OI)(CI)M /C /Q
rem Files left with a broken/empty ACL can only be reset by their owner: take ownership (Administrators) first.
takeown /F "%DATA%" /R /A /D Y >nul 2>&1
icacls "%DATA%\*" /reset /T /C /Q

rem Service: delayed auto-start; restart on crash (60 s, 60 s, 5 min; reset after 1 day).
rem failureflag 0 = recovery only on a crash, so a clean self-stop (tray Exit) is not restarted.
sc.exe config %SVC% start= delayed-auto
sc.exe failure %SVC% reset= 86400 actions= restart/60000/restart/60000/restart/300000
sc.exe failureflag %SVC% 0

rem Service DACL = Windows default for a new service + start/stop/query for the installing user:
rem   (A;;CCLCSWRPWPDTLOCRRC;;;SID)  CC=query config LC=query status SW=enum deps RP=start WP=stop DT=pause LO=interrogate CR=user-defined control RC=read control
sc.exe sdset %SVC% "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)(A;;CCLCSWRPWPDTLOCRRC;;;%SID%)S:(AU;FA;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;WD)"
exit /b 0
