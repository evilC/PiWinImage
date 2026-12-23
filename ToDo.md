# ToDo

* Replace PS1 files with native C# implementation
* Install dependencies into WSL
* Are we verifying usbipd dependency is installed?
* Before any operation, perform sanity check:
  * Make sure reader is still force bound (User could have changed using another app)  
    Is this reasonable to do for the linux side? Would require it to signal windows to make a usbipd check?
  * Ensure only one card is in reader
* Add version information to backups?  
  If we later eg add features (eg mounting of data partition), it should be easy to detect what each backup supports  
  How to make CLI backups work with GUI?  
  Thinking to add metadata for which app was used to make the backup (CLI / GUI), but also maybe change my existing CLI backups to have aforementioned version information. Maybe keep the manifest.txt and other files for backwards compatibility, and add a new JSON file for the manifest?
* Do we want checksums for backups?
  Only use is to be able to verify whether the compressed partition image is unchanged.  
  Not currently verified.  
  Take some time to complete.
* Implement shrink option.  
  As it stands, restoring an image from a 64GB card to a 32GB card would fail, even if used space was <32GB.  
  This is because whilst backups are sparse, the restore places data at the block they were at.
