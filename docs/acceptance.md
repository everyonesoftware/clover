# Clover acceptance checklist

## Automatic peer introductions (physical acceptance pending)

Use two Windows PCs and a physical Android phone on isolated test profiles and a trusted LAN with peer traffic allowed. Use Windows 11 for Android TLS 1.3 interoperability and Android API 29+ with scoped ingress capability. Verify actual test traffic stays on on-link Ethernet or Wi-Fi. No VPN or additional networking client is required; do not change router or firewall settings without separate approval or bypass Clover approval. See the [protocol](../contracts/paired-device-transitivity.md).

- [ ] Update all three devices. Check that **Devices** opens normally and there is no separate LAN Mesh action or Android LAN network panel. Existing direct pairings remain.
- [ ] Pair TOWER with FRAMEWORK and the phone with FRAMEWORK via **Add Device**, with approval on both sides. Do not pair TOWER with the phone. Keep Devices open on the phone and Windows tray services running.
- [ ] TOWER and the phone learn about each other in ordinary Devices. Learned devices expose no hardware or route management reserved for paired devices.
- [ ] After both have learned each other, quit Clover on FRAMEWORK or disconnect it. Reopen Devices on TOWER and the phone to get fresh verification evidence, and verify their direct LAN connections in both directions, without FRAMEWORK's traffic or approval.
- [ ] Restart and verify durable introductions. Forget a direct pairing on a disposable profile and check propagation: a peer without a remaining trusted path disappears; an alternate path may keep it listed. Reject older or forged updates; seeing a device does not prove reachability.
- [ ] With the introducer still offline and Devices open at both introduced endpoints, select the learned peer and verify its introducer and LAN status. Press **Pair** from the device-name row. Confirm on one side and cancel on the other: neither device should become paired and both should still show the introduction. Retry, compare and approve the code on both devices; confirm the ordinary paired-device UI replaces the introduction on both, survives restart, and uses normal overview and route recovery. Repeat with the other platform initiating on disposable profiles. Do not approve a mismatched code or treat an uncertain acknowledgement as successful pairing.

## Background availability (physical acceptance pending)

Use the same isolated LAN and disposable profiles as above, with both apps on the candidate build and no direct pairing between the endpoints. See the [background availability contract](../contracts/background-availability.md). Keep the introducer offline after both endpoints have learned each other. Stage or reset only the disposable pairing state between directions; firmware, personal pairings, and firewall policy are not part of this test.

- [ ] With notifications allowed, open Clover on the Pixel and return to the phone's home screen without changing Clover settings. Initiate from Framework. Require one generic notification on the Pixel, no unsolicited activity launch, no code in the notification, and no trust saved before both approve the matching code.
- [ ] On disposable profiles, reverse the direction with Framework's Devices window closed and its tray process running. Require the Windows notification to open the exact live confirmation. Check ordinary paired-device views and durable trust on both endpoints after approval.
- [ ] Approve on just one side and let the other request expire or decline. Neither endpoint should save trust. Tap a stale notification while a new request exists, send an unknown-peer attempt, and retry rapidly from an authorized peer. Require no wrong-session prompt, no unknown-peer notification, and bounded repeat notifications.
- [ ] As directly paired peers, verify reachability, recover a route and request hardware details while the receiver's UI is closed, including a receiver upgraded from an older build where sharing was off. An introduced but unpaired peer must never receive a snapshot.
- [ ] Stop Clover through Android's system controls, quit Windows Clover, remove the route, and revoke a disposable pairing in separate in-flight cases. Require retirement of the relevant work, no stale notification activation or new trust from a retired request, and preservation of unrelated pairings and routes. With notifications denied, verify already paired devices still work in the background but introduced pairing cannot alert the user. Check an Android idle period separately; don't treat an ongoing notification as proof of connectivity.

## Automatic LAN route recovery (physical acceptance pending)

Use a Windows PC and a physical Android phone with a disposable direct pairing. Keep the Windows tray and Android foreground service running but leave both Devices screens closed. Record the IPs and pairing identities before the test. Use an owner-approved test LAN where a reconnect can yield a different IPv4 address without changing router settings; a Wi-Fi toggle alone is not evidence of churn.

- [ ] Take the phone offline, leave the PC's network unchanged, then reconnect the phone on the same LAN with a confirmed different IPv4 address. Before interacting with either UI, capture fresh authenticated LAN route evidence in both directions at the current addresses. Record elapsed time from network return to verification and confirm the pairing identities did not change.
- [ ] Repeat with Windows changing address while the phone stays on the same address; then take both peers offline and bring them back with both addresses changed. Include an outage long enough to leave the quick retry phase. Require authenticated on-link LAN recovery without Retry, Add Device or foregrounding.
- [ ] For the separate introduced-peer scenario, let both endpoints learn each other first, take the introducer offline, and repeat address churn. Record whether the endpoints independently reestablish authenticated LAN connectivity; a result for directly paired devices does not establish this behavior.

## Paired peer liveness (physical acceptance pending)

- [ ] With a directly paired Android phone and its Windows hardware details left open, turn off only the phone's Wi-Fi. Verify Windows marks the device unreachable, shows the retry countdown in the route row, and removes live hardware values without pressing **Retry routes**. Turn Wi-Fi on again and verify fresh hardware details and verified route evidence return without interacting with Windows. Reverse the roles. Repeat with a confirmed different endpoint IP and when the inspector is hidden during the outage, then restored.
- [ ] Measure successful lightweight probes per minute with the inspector shown and hidden. Record detection and recovery latency separately, including an extended outage. Capture initial direct verification and a completed incoming receipt before measuring deferred checks. Confirm local failure or network change brings back direct probing and that repeated incoming receipts cannot indefinitely prevent direct verification. Do not log credentials or pairing codes.

## Manual peer ping (physical acceptance pending)

- [ ] On directly paired Windows and Android devices, open **Network**, select the pulse icon, and run Ping in both directions. Verify that latency and the best/average/loss summary update, and that the diagnostic names the actual LAN path, not a virtual IP. Compare a quiet and a busy LAN without treating fixture timings as a performance baseline.
- [ ] Turn off the remote device's Wi-Fi during a run. Verify that a missing reply appears as a gap, not a latency spike, and that hiding the panel or selecting a different peer stops the old run. Verify that the separate route refresh still works. Restore Wi-Fi and verify a fresh run starts with empty history.

## Windows tray and network-change regression

- [ ] Independently of two-device recovery, run the native Windows tray and Devices lifecycle check on an isolated profile. Close Devices without quitting from the tray, change the Windows LAN connection while Devices stays closed, then use **Open Clover** to reopen Devices. Verify the tray stays running, the window opens normally, and opening **Add Device** shows current scoped LAN state, not addresses or results from the previous scope. Repeat with no eligible LAN and after it returns. Require no restart, stale discovery rows or unsolicited pairing prompt; verify existing pairing identities are unchanged. Record native window evidence separately from live peer acceptance.

## Historical storage acceptance (retired)

These were the original success criteria for the retired storage work, and are not active build or release gates.

- [ ] 1. Run the Windows Clover Service on Windows.
- [ ] 2. Run the Android Clover Service on Android.
- [ ] 3. Pair devices through the graphical interface.
- [ ] 4. Open native Clover Browser on both devices.
- [ ] 5. Drag a file into Windows Browser.
- [ ] 6. Observe it become an Item.
- [ ] 7. Inspect automatically populated Attributes.
- [ ] 8. Observe the Item appear on Android.
- [ ] 9. Open or download its content on Android.
- [ ] 10. Upload from Android and observe it on Windows.
- [ ] 11. Browse and manage Collections through the GUI.
- [ ] 12. Create and execute a saved Query through the GUI.
- [ ] 13. Create an ItemVersion and retrieve the unchanged previous version.
- [ ] 14. Change AccessPolicy and verify current/historical authorization under the approved offline-access model.
- [ ] 15. Pin to a device and read verified content while disconnected.
- [ ] 16. Inspect actual replication and placement state through the GUI.

Initial scope: transactional local shared engine, native binding feasibility and native local import/browse UI. Pairing, distributed metadata, replication, policy planning, saved Queries and production publication are later slices unless implementation evidence explicitly records otherwise. Local repository ownership is not a substitute for tested application authorization.
