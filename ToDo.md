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