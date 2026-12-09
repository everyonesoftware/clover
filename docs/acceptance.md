# Clover acceptance checklist

## Three-device LAN mesh (planned)

These checks require two Windows PCs and a physical Android phone, with Tailscale and other relay paths excluded from the test. A compile, loopback test or emulator result is not physical acceptance.

- [ ] Explicitly join the first Windows PC to the test network managed by the second PC, without promoting any existing pairings.
- [ ] Add the phone on the second PC with confirmation on both devices. The first PC discovers membership without a second approval and distinguishes an unverified path from a verified path.
- [ ] Take the second PC offline before the first PC attempts to reach the phone. Verify a new mutually authenticated direct LAN connection in both directions and confirm no forwarding through the second PC.
- [ ] Restart and verify saved membership. Reject older revisions and invalid signatures; never treat an endpoint hint as identity proof.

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
