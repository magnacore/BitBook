// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Resources;

namespace BitBook.App.Localization;

/// <summary>
/// Every user-visible text of the app (TODO 4.11), from <c>Strings.resx</c> in the reader's UI culture (a translation is
/// <c>Strings.&lt;culture&gt;.resx</c>). One property per resource name: <c>StringsTests</c> checks the two match, so a
/// text added to one and not the other fails the build.
/// </summary>
public static class Strings
{
    private static readonly ResourceManager Resources = new("BitBook.App.Localization.Strings", typeof(Strings).Assembly);

    /// <summary>The culture texts are read in; <see langword="null"/> follows <see cref="CultureInfo.CurrentUICulture"/>.</summary>
    public static CultureInfo? Culture { get; set; }

    /// <summary>"A few words about you"</summary>
    public static string AFewWordsAboutYou => Get(nameof(AFewWordsAboutYou));

    /// <summary>"A passphrase for this device"</summary>
    public static string APassphraseForThisDevice => Get(nameof(APassphraseForThisDevice));

    /// <summary>"A private social network between friends who met face to face. Your posts live in a folder on your devices, and sync straight to your friends."</summary>
    public static string APrivateSocialNetworkBetweenFriends => Get(nameof(APrivateSocialNetworkBetweenFriends));

    /// <summary>"A relay helps your friends reach you when a direct connection isn't possible. It can't read anything. Use your own, or a friend's."</summary>
    public static string ARelayHelpsYourFriendsReach => Get(nameof(ARelayHelpsYourFriendsReach));

    /// <summary>"Add a device"</summary>
    public static string AddADevice => Get(nameof(AddADevice));

    /// <summary>"Add a friend"</summary>
    public static string AddAFriend => Get(nameof(AddAFriend));

    /// <summary>"Add this device to my account"</summary>
    public static string AddThisDeviceToMyAccount => Get(nameof(AddThisDeviceToMyAccount));

    /// <summary>"Another machine used this device's keys, so this device stopped posting to protect your account. Give it new keys, pair it again with one of your devices, and revoke the old entry."</summary>
    public static string AnotherMachineUsedThisDevicesKeys => Get(nameof(AnotherMachineUsedThisDevicesKeys));

    /// <summary>"BitBook"</summary>
    public static string AppName => Get(nameof(AppName));

    /// <summary>"Approve"</summary>
    public static string Approve => Get(nameof(Approve));

    /// <summary>"Approved"</summary>
    public static string Approved => Get(nameof(Approved));

    /// <summary>"Are you at home? On a network you trust, your devices and friends nearby find each other directly."</summary>
    public static string AreYouAtHomeOnA => Get(nameof(AreYouAtHomeOnA));

    /// <summary>"Attach"</summary>
    public static string Attach => Get(nameof(Attach));

    /// <summary>"Attach files"</summary>
    public static string AttachFiles => Get(nameof(AttachFiles));

    /// <summary>"Attach"</summary>
    public static string AttachTitle => Get(nameof(AttachTitle));

    /// <summary>"{0} · checking"</summary>
    public static string AttachmentChecking => Get(nameof(AttachmentChecking));

    /// <summary>"{0} of {1}"</summary>
    public static string AttachmentDownloading => Get(nameof(AttachmentDownloading));

    /// <summary>"{0} · download failed, tap to retry"</summary>
    public static string AttachmentFailed => Get(nameof(AttachmentFailed));

    /// <summary>"{0} · {1} · tap to download"</summary>
    public static string AttachmentNotDownloaded => Get(nameof(AttachmentNotDownloaded));

    /// <summary>"{0} · {1}"</summary>
    public static string AttachmentReady => Get(nameof(AttachmentReady));

    /// <summary>"Audience"</summary>
    public static string Audience => Get(nameof(Audience));

    /// <summary>"Friends"</summary>
    public static string AudienceFriends => Get(nameof(AudienceFriends));

    /// <summary>"Message"</summary>
    public static string AudienceMessage => Get(nameof(AudienceMessage));

    /// <summary>"Audiences"</summary>
    public static string Audiences => Get(nameof(Audiences));

    /// <summary>"Back"</summary>
    public static string Back => Get(nameof(Back));

    /// <summary>"Back up…"</summary>
    public static string BackUpNow => Get(nameof(BackUpNow));

    /// <summary>"Back up to (an empty folder)"</summary>
    public static string BackUpTo => Get(nameof(BackUpTo));

    /// <summary>"Backed up {0} files ({1})"</summary>
    public static string BackedUp => Get(nameof(BackedUp));

    /// <summary>"Backup"</summary>
    public static string Backup => Get(nameof(Backup));

    /// <summary>"Bio"</summary>
    public static string Bio => Get(nameof(Bio));

    /// <summary>"BitBook can't start"</summary>
    public static string BitBookCantStart => Get(nameof(BitBookCantStart));

    /// <summary>"BitBook friends meet face to face. When you're with a friend, show them your code."</summary>
    public static string BitBookFriendsMeetFaceToFace => Get(nameof(BitBookFriendsMeetFaceToFace));

    /// <summary>"BitBook's background service isn't running"</summary>
    public static string BitBooksBackgroundServiceIsntRunning => Get(nameof(BitBooksBackgroundServiceIsntRunning));

    /// <summary>"Block"</summary>
    public static string Block => Get(nameof(Block));

    /// <summary>"Blocked: {0}"</summary>
    public static string Blocked0 => Get(nameof(Blocked0));

    /// <summary>"Blocked"</summary>
    public static string BlockedDone => Get(nameof(BlockedDone));

    /// <summary>"Cancel"</summary>
    public static string Cancel => Get(nameof(Cancel));

    /// <summary>"Change passphrase"</summary>
    public static string ChangePassphrase => Get(nameof(ChangePassphrase));

    /// <summary>"Chats"</summary>
    public static string Chats => Get(nameof(Chats));

    /// <summary>"Check"</summary>
    public static string Check => Get(nameof(Check));

    /// <summary>"Choose a passphrase."</summary>
    public static string ChooseAPassphrase => Get(nameof(ChooseAPassphrase));

    /// <summary>"Close"</summary>
    public static string Close => Get(nameof(Close));

    /// <summary>"Comment"</summary>
    public static string Comment => Get(nameof(Comment));

    /// <summary>"Comment sent"</summary>
    public static string CommentSent => Get(nameof(CommentSent));

    /// <summary>"Comments"</summary>
    public static string Comments => Get(nameof(Comments));

    /// <summary>"Words {0}"</summary>
    public static string ConfirmWordsPrompt => Get(nameof(ConfirmWordsPrompt));

    /// <summary>"Connecting…"</summary>
    public static string Connecting => Get(nameof(Connecting));

    /// <summary>"Connecting to BitBook…"</summary>
    public static string ConnectingToBitBook => Get(nameof(ConnectingToBitBook));

    /// <summary>"Continue"</summary>
    public static string Continue => Get(nameof(Continue));

    /// <summary>"Copy link"</summary>
    public static string CopyLink => Get(nameof(CopyLink));

    /// <summary>"Create"</summary>
    public static string Create => Get(nameof(Create));

    /// <summary>"Create my account"</summary>
    public static string CreateMyAccount => Get(nameof(CreateMyAccount));

    /// <summary>"Current passphrase"</summary>
    public static string CurrentPassphrase => Get(nameof(CurrentPassphrase));

    /// <summary>"d MMM yyyy"</summary>
    public static string DateFormat => Get(nameof(DateFormat));

    /// <summary>"Delete"</summary>
    public static string Delete => Get(nameof(Delete));

    /// <summary>"Deleted"</summary>
    public static string Deleted => Get(nameof(Deleted));

    /// <summary>"Device added"</summary>
    public static string DeviceAdded => Get(nameof(DeviceAdded));

    /// <summary>"Device name"</summary>
    public static string DeviceName => Get(nameof(DeviceName));

    /// <summary>"Devices"</summary>
    public static string Devices => Get(nameof(Devices));

    /// <summary>"direct"</summary>
    public static string Direct => Get(nameof(Direct));

    /// <summary>"Disk nearly full"</summary>
    public static string DiskNearlyFull => Get(nameof(DiskNearlyFull));

    /// <summary>"Does the new device show the same code?"</summary>
    public static string DoesTheNewDeviceShowThe => Get(nameof(DoesTheNewDeviceShowThe));

    /// <summary>"Does your other device show this code?"</summary>
    public static string DoesYourOtherDeviceShowThis => Get(nameof(DoesYourOtherDeviceShowThis));

    /// <summary>"Done"</summary>
    public static string Done => Get(nameof(Done));

    /// <summary>"Download"</summary>
    public static string Download => Get(nameof(Download));

    /// <summary>"Edit"</summary>
    public static string Edit => Get(nameof(Edit));

    /// <summary>"Edit the post"</summary>
    public static string EditThePost => Get(nameof(EditThePost));

    /// <summary>"· edited"</summary>
    public static string Edited => Get(nameof(Edited));

    /// <summary>"Friends"</summary>
    public static string Friends => Get(nameof(Friends));

    /// <summary>"Friends (everyone)"</summary>
    public static string FriendsEveryone => Get(nameof(FriendsEveryone));

    /// <summary>"Friends' new devices"</summary>
    public static string FriendsNewDevices => Get(nameof(FriendsNewDevices));

    /// <summary>"from {0}"</summary>
    public static string FromSource => Get(nameof(FromSource));

    /// <summary>"Give this device new keys"</summary>
    public static string GiveThisDeviceNewKeys => Get(nameof(GiveThisDeviceNewKeys));

    /// <summary>"I copied it"</summary>
    public static string ICopiedIt => Get(nameof(ICopiedIt));

    /// <summary>"I moved it here"</summary>
    public static string IMovedItHere => Get(nameof(IMovedItHere));

    /// <summary>"I wrote it down"</summary>
    public static string IWroteItDown => Get(nameof(IWroteItDown));

    /// <summary>"I'm new to BitBook"</summary>
    public static string ImNewToBitBook => Get(nameof(ImNewToBitBook));

    /// <summary>"Invite link"</summary>
    public static string InviteLink => Get(nameof(InviteLink));

    /// <summary>"Invite QR code"</summary>
    public static string InviteQRCode => Get(nameof(InviteQRCode));

    /// <summary>"It starts with the app. If it doesn't, start bitbookd, or reinstall BitBook. Retrying…"</summary>
    public static string ItStartsWithTheAppIf => Get(nameof(ItStartsWithTheAppIf));

    /// <summary>"just now"</summary>
    public static string JustNow => Get(nameof(JustNow));

    /// <summary>"Last seen {0}"</summary>
    public static string LastSeen0 => Get(nameof(LastSeen0));

    /// <summary>"Last synced {0}"</summary>
    public static string LastSynced0 => Get(nameof(LastSynced0));

    /// <summary>"Laugh"</summary>
    public static string Laugh => Get(nameof(Laugh));

    /// <summary>"Like"</summary>
    public static string Like => Get(nameof(Like));

    /// <summary>"Looking for a source…"</summary>
    public static string LookingForSource => Get(nameof(LookingForSource));

    /// <summary>"Make primary"</summary>
    public static string MakePrimary => Get(nameof(MakePrimary));

    /// <summary>"Me"</summary>
    public static string Me => Get(nameof(Me));

    /// <summary>"Meet a friend and scan their code: your account comes back from their copy of your posts."</summary>
    public static string MeetAFriendAndScanTheir => Get(nameof(MeetAFriendAndScanTheir));

    /// <summary>"Members pass posts on to each other"</summary>
    public static string MembersPassPostsOnToEach => Get(nameof(MembersPassPostsOnToEach));

    /// <summary>"Merge device lists (after a warning)"</summary>
    public static string MergeDeviceListsAfterAWarning => Get(nameof(MergeDeviceListsAfterAWarning));

    /// <summary>"Merged"</summary>
    public static string Merged => Get(nameof(Merged));

    /// <summary>"Message"</summary>
    public static string Message => Get(nameof(Message));

    /// <summary>"{0} of your phrase, separated by spaces:"</summary>
    public static string N0OfYourPhraseSeparatedBy => Get(nameof(N0OfYourPhraseSeparatedBy));

    /// <summary>"{0} friends"</summary>
    public static string NFriends => Get(nameof(NFriends));

    /// <summary>"never"</summary>
    public static string Never => Get(nameof(Never));

    /// <summary>"New audience, for example close"</summary>
    public static string NewAudienceForExampleClose => Get(nameof(NewAudienceForExampleClose));

    /// <summary>"New audience name"</summary>
    public static string NewAudienceName => Get(nameof(NewAudienceName));

    /// <summary>"New passphrase"</summary>
    public static string NewPassphrase => Get(nameof(NewPassphrase));

    /// <summary>"New post"</summary>
    public static string NewPost => Get(nameof(NewPost));

    /// <summary>"New posts"</summary>
    public static string NewPosts => Get(nameof(NewPosts));

    /// <summary>"No"</summary>
    public static string No => Get(nameof(No));

    /// <summary>"No conversations yet. Friends appear here once you have some."</summary>
    public static string NoConversationsYetFriendsAppearHere => Get(nameof(NoConversationsYetFriendsAppearHere));

    /// <summary>"No friends yet. BitBook friends meet face to face: show your code, or scan theirs."</summary>
    public static string NoFriendsYetBitBookFriendsMeet => Get(nameof(NoFriendsYetBitBookFriendsMeet));

    /// <summary>"This device doesn't keep your identity key. To add, revoke or change the primary, type your recovery phrase: it's used for that once and not kept."</summary>
    public static string NoIdentityKeyHereUseThePhrase => Get(nameof(NoIdentityKeyHereUseThePhrase));

    /// <summary>"No posts yet. Invite a friend face to face."</summary>
    public static string NoPostsYetInviteAFriend => Get(nameof(NoPostsYetInviteAFriend));

    /// <summary>"No QR code was found."</summary>
    public static string NoQrFound => Get(nameof(NoQrFound));

    /// <summary>"No QR code was found in that picture."</summary>
    public static string NoQrInPicture => Get(nameof(NoQrInPicture));

    /// <summary>"No relay"</summary>
    public static string NoRelay => Get(nameof(NoRelay));

    /// <summary>"No relay is set: friends behind strict networks may not reach you. Add one in Settings (Network · Relays)."</summary>
    public static string NoRelayIsSetFriendsBehind => Get(nameof(NoRelayIsSetFriendsBehind));

    /// <summary>"Not now"</summary>
    public static string NotNow => Get(nameof(NotNow));

    /// <summary>"Offline"</summary>
    public static string Offline => Get(nameof(Offline));

    /// <summary>"Older posts"</summary>
    public static string OlderPosts => Get(nameof(OlderPosts));

    /// <summary>"On your other device, open Me, Devices, and scan this code (or paste the link)."</summary>
    public static string OnYourOtherDeviceOpenMe => Get(nameof(OnYourOtherDeviceOpenMe));

    /// <summary>"1 friend"</summary>
    public static string OneFriend => Get(nameof(OneFriend));

    /// <summary>"Only you serve its posts"</summary>
    public static string OnlyYouServeItsPosts => Get(nameof(OnlyYouServeItsPosts));

    /// <summary>"Open"</summary>
    public static string Open => Get(nameof(Open));

    /// <summary>"Open a picture of it"</summary>
    public static string OpenAPictureOfIt => Get(nameof(OpenAPictureOfIt));

    /// <summary>"Open BitBook"</summary>
    public static string OpenBitBook => Get(nameof(OpenBitBook));

    /// <summary>"Or paste their link"</summary>
    public static string OrPasteTheirLink => Get(nameof(OrPasteTheirLink));

    /// <summary>"Pairing code"</summary>
    public static string PairingCode => Get(nameof(PairingCode));

    /// <summary>"Pairing QR code"</summary>
    public static string PairingQRCode => Get(nameof(PairingQRCode));

    /// <summary>"Passphrase"</summary>
    public static string Passphrase => Get(nameof(Passphrase));

    /// <summary>"Passphrase again"</summary>
    public static string PassphraseAgain => Get(nameof(PassphraseAgain));

    /// <summary>"Passphrase changed"</summary>
    public static string PassphraseChanged => Get(nameof(PassphraseChanged));

    /// <summary>"The two passphrases differ."</summary>
    public static string PassphrasesDiffer => Get(nameof(PassphrasesDiffer));

    /// <summary>"Paste the link"</summary>
    public static string PasteTheLink => Get(nameof(PasteTheLink));

    /// <summary>"{0}. {1}"</summary>
    public static string PhraseWord => Get(nameof(PhraseWord));

    /// <summary>"A picture of the QR code"</summary>
    public static string PictureOfQr => Get(nameof(PictureOfQr));

    /// <summary>"Post"</summary>
    public static string Post => Get(nameof(Post));

    /// <summary>"Post text"</summary>
    public static string PostText => Get(nameof(PostText));

    /// <summary>"Posted"</summary>
    public static string Posted => Get(nameof(Posted));

    /// <summary>"Primary"</summary>
    public static string Primary => Get(nameof(Primary));

    /// <summary>"Primary changed"</summary>
    public static string PrimaryChanged => Get(nameof(PrimaryChanged));

    /// <summary>"Profile saved"</summary>
    public static string ProfileSaved => Get(nameof(ProfileSaved));

    /// <summary>"Quit"</summary>
    public static string Quit => Get(nameof(Quit));

    /// <summary>"Recover"</summary>
    public static string Recover => Get(nameof(Recover));

    /// <summary>"Recovery phrase"</summary>
    public static string RecoveryPhrase => Get(nameof(RecoveryPhrase));

    /// <summary>"Refuse"</summary>
    public static string Refuse => Get(nameof(Refuse));

    /// <summary>"Refused"</summary>
    public static string Refused => Get(nameof(Refused));

    /// <summary>"Reject"</summary>
    public static string Reject => Get(nameof(Reject));

    /// <summary>"Rejected"</summary>
    public static string Rejected => Get(nameof(Rejected));

    /// <summary>"Relay address"</summary>
    public static string RelayAddress => Get(nameof(RelayAddress));

    /// <summary>"Enter the relay's address, starting with https:// (your own, or a friend's)."</summary>
    public static string RelayNeedsHttps => Get(nameof(RelayNeedsHttps));

    /// <summary>"relayed"</summary>
    public static string Relayed => Get(nameof(Relayed));

    /// <summary>"Remove"</summary>
    public static string Remove => Get(nameof(Remove));

    /// <summary>"Request sent to {0}"</summary>
    public static string RequestSentTo => Get(nameof(RequestSentTo));

    /// <summary>"Restore"</summary>
    public static string Restore => Get(nameof(Restore));

    /// <summary>"Restore with my recovery phrase"</summary>
    public static string RestoreWithMyRecoveryPhrase => Get(nameof(RestoreWithMyRecoveryPhrase));

    /// <summary>"Revoke"</summary>
    public static string Revoke => Get(nameof(Revoke));

    /// <summary>"Revoked"</summary>
    public static string Revoked => Get(nameof(Revoked));

    /// <summary>"Full device"</summary>
    public static string RoleFull => Get(nameof(RoleFull));

    /// <summary>"Always-on node"</summary>
    public static string RoleNode => Get(nameof(RoleNode));

    /// <summary>"Storage (keeps encrypted copies)"</summary>
    public static string RoleStorage => Get(nameof(RoleStorage));

    /// <summary>"Save"</summary>
    public static string Save => Get(nameof(Save));

    /// <summary>"Save {0}"</summary>
    public static string Save0 => Get(nameof(Save0));

    /// <summary>"Save profile"</summary>
    public static string SaveProfile => Get(nameof(SaveProfile));

    /// <summary>"Saved"</summary>
    public static string Saved => Get(nameof(Saved));

    /// <summary>"Saved: it takes effect at the next unlock"</summary>
    public static string SavedNextUnlock => Get(nameof(SavedNextUnlock));

    /// <summary>"Scan its code"</summary>
    public static string ScanItsCode => Get(nameof(ScanItsCode));

    /// <summary>"Scan their code"</summary>
    public static string ScanTheirCode => Get(nameof(ScanTheirCode));

    /// <summary>"Send"</summary>
    public static string Send => Get(nameof(Send));

    /// <summary>"Send comment"</summary>
    public static string SendComment => Get(nameof(SendComment));

    /// <summary>"Send friend request"</summary>
    public static string SendFriendRequest => Get(nameof(SendFriendRequest));

    /// <summary>"Send"</summary>
    public static string SendTitle => Get(nameof(SendTitle));

    /// <summary>"Sent. Check that their screen shows the code {0}."</summary>
    public static string SentCheckThatTheirScreenShows => Get(nameof(SentCheckThatTheirScreenShows));

    /// <summary>"BitBook's background service isn't running."</summary>
    public static string ServiceNotRunning => Get(nameof(ServiceNotRunning));

    /// <summary>"{0}: {1}."</summary>
    public static string SettingInvalid => Get(nameof(SettingInvalid));

    /// <summary>" · from the next unlock"</summary>
    public static string SettingNextUnlock => Get(nameof(SettingNextUnlock));

    /// <summary>" · shared with your devices"</summary>
    public static string SettingShared => Get(nameof(SettingShared));

    /// <summary>"Settings"</summary>
    public static string Settings => Get(nameof(Settings));

    /// <summary>"Appearance"</summary>
    public static string SettingsAppearance => Get(nameof(SettingsAppearance));

    /// <summary>"Show in folder"</summary>
    public static string ShowInFolder => Get(nameof(ShowInFolder));

    /// <summary>"Show in folder. BitBook doesn't open this kind of file, because it could be a program."</summary>
    public static string ShowInFolderHint => Get(nameof(ShowInFolderHint));

    /// <summary>"Show my code"</summary>
    public static string ShowMyCode => Get(nameof(ShowMyCode));

    /// <summary>"Show my code now"</summary>
    public static string ShowMyCodeNow => Get(nameof(ShowMyCodeNow));

    /// <summary>"{0:0.0} GB"</summary>
    public static string SizeGB => Get(nameof(SizeGB));

    /// <summary>"{0:0} KB"</summary>
    public static string SizeKB => Get(nameof(SizeKB));

    /// <summary>"{0:0.0} MB"</summary>
    public static string SizeMB => Get(nameof(SizeMB));

    /// <summary>"{0} free"</summary>
    public static string SpaceFree => Get(nameof(SpaceFree));

    /// <summary>"Start when I sign in to this computer"</summary>
    public static string StartAtSignIn => Get(nameof(StartAtSignIn));

    /// <summary>"This couldn't be changed: {0}"</summary>
    public static string StartAtSignInFailed => Get(nameof(StartAtSignInFailed));

    /// <summary>"Posts then come and go before you open the app, once BitBook is unlocked…"</summary>
    public static string StartAtSignInHint => Get(nameof(StartAtSignInHint));

    /// <summary>"Sync now"</summary>
    public static string SyncNow => Get(nameof(SyncNow));

    /// <summary>"Sync status"</summary>
    public static string SyncStatus => Get(nameof(SyncStatus));

    /// <summary>"Synced"</summary>
    public static string Synced => Get(nameof(Synced));

    /// <summary>"Syncing {0} files"</summary>
    public static string SyncingFiles => Get(nameof(SyncingFiles));

    /// <summary>"Syncing 1 file"</summary>
    public static string SyncingOneFile => Get(nameof(SyncingOneFile));

    /// <summary>"The passphrase again"</summary>
    public static string ThePassphraseAgain => Get(nameof(ThePassphraseAgain));

    /// <summary>"This computer"</summary>
    public static string ThisComputer => Get(nameof(ThisComputer));

    /// <summary>"This device"</summary>
    public static string ThisDevice => Get(nameof(ThisDevice));

    /// <summary>"This device gets its own keys. One of your devices then adds it, after you compare a code on both screens."</summary>
    public static string ThisDeviceGetsItsOwnKeys => Get(nameof(ThisDeviceGetsItsOwnKeys));

    /// <summary>"This device's name"</summary>
    public static string ThisDevicesName => Get(nameof(ThisDevicesName));

    /// <summary>"This device's name, for example Laptop"</summary>
    public static string ThisDevicesNameForExampleLaptop => Get(nameof(ThisDevicesNameForExampleLaptop));

    /// <summary>"This device's name (if it pairs again)"</summary>
    public static string ThisDevicesNameIfItPairs => Get(nameof(ThisDevicesNameIfItPairs));

    /// <summary>"This folder was last used on another computer or user account. If you moved it here, it carries on as before. If you copied it to add this computer, this copy becomes a new device of your account."</summary>
    public static string ThisFolderWasLastUsedOn => Get(nameof(ThisFolderWasLastUsedOn));

    /// <summary>"{0} ago"</summary>
    public static string TimeAgo => Get(nameof(TimeAgo));

    /// <summary>"{0}d"</summary>
    public static string TimeDays => Get(nameof(TimeDays));

    /// <summary>"HH:mm"</summary>
    public static string TimeFormat => Get(nameof(TimeFormat));

    /// <summary>"{0}h"</summary>
    public static string TimeHours => Get(nameof(TimeHours));

    /// <summary>"{0}m"</summary>
    public static string TimeMinutes => Get(nameof(TimeMinutes));

    /// <summary>"now"</summary>
    public static string TimeNow => Get(nameof(TimeNow));

    /// <summary>"Timeline"</summary>
    public static string Timeline => Get(nameof(Timeline));

    /// <summary>"Add a friend"</summary>
    public static string TitleAddFriend => Get(nameof(TitleAddFriend));

    /// <summary>"Audiences"</summary>
    public static string TitleAudiences => Get(nameof(TitleAudiences));

    /// <summary>"Chats"</summary>
    public static string TitleChats => Get(nameof(TitleChats));

    /// <summary>"Devices"</summary>
    public static string TitleDevices => Get(nameof(TitleDevices));

    /// <summary>"This device's keys are in use elsewhere"</summary>
    public static string TitleDuplicate => Get(nameof(TitleDuplicate));

    /// <summary>"Friends"</summary>
    public static string TitleFriends => Get(nameof(TitleFriends));

    /// <summary>"Invite a friend"</summary>
    public static string TitleInvite => Get(nameof(TitleInvite));

    /// <summary>"Me"</summary>
    public static string TitleMe => Get(nameof(TitleMe));

    /// <summary>"Was this folder moved or copied?"</summary>
    public static string TitleMoveOrCopy => Get(nameof(TitleMoveOrCopy));

    /// <summary>"New post"</summary>
    public static string TitleNewPost => Get(nameof(TitleNewPost));

    /// <summary>"Post"</summary>
    public static string TitlePost => Get(nameof(TitlePost));

    /// <summary>"Settings"</summary>
    public static string TitleSettings => Get(nameof(TitleSettings));

    /// <summary>"Sync"</summary>
    public static string TitleSync => Get(nameof(TitleSync));

    /// <summary>"Timeline"</summary>
    public static string TitleTimeline => Get(nameof(TitleTimeline));

    /// <summary>"Unlock"</summary>
    public static string TitleUnlock => Get(nameof(TitleUnlock));

    /// <summary>"The passphrase protects your keys. Your posts and photos are stored as ordinary files, so turn on your computer's disk encryption (BitLocker, FileVault or LUKS) to protect them if it's lost or stolen."</summary>
    public static string TurnOnDiskEncryption => Get(nameof(TurnOnDiskEncryption));

    /// <summary>"Type your recovery phrase. If this folder holds a backup, it comes back as it was; otherwise a friend brings it back."</summary>
    public static string TypeYourRecoveryPhraseIfThis => Get(nameof(TypeYourRecoveryPhraseIfThis));

    /// <summary>"Unblock"</summary>
    public static string Unblock => Get(nameof(Unblock));

    /// <summary>"Unblocked"</summary>
    public static string Unblocked => Get(nameof(Unblocked));

    /// <summary>"Unfriend"</summary>
    public static string Unfriend => Get(nameof(Unfriend));

    /// <summary>"Unfriended"</summary>
    public static string Unfriended => Get(nameof(Unfriended));

    /// <summary>"Unlock"</summary>
    public static string Unlock => Get(nameof(Unlock));

    /// <summary>"Use the pasted code"</summary>
    public static string UseThePastedCode => Get(nameof(UseThePastedCode));

    /// <summary>"Valid until {0}"</summary>
    public static string ValidUntil0 => Get(nameof(ValidUntil0));

    /// <summary>"Wants to be friends. Check their screen shows {0}."</summary>
    public static string WantsToBeFriendsCheckTheir => Get(nameof(WantsToBeFriendsCheckTheir));

    /// <summary>"Welcome back"</summary>
    public static string WelcomeBack => Get(nameof(WelcomeBack));

    /// <summary>"Welcome to BitBook"</summary>
    public static string WelcomeToBitBook => Get(nameof(WelcomeToBitBook));

    /// <summary>"What's new?"</summary>
    public static string WhatsNew => Get(nameof(WhatsNew));

    /// <summary>"Who can see it"</summary>
    public static string WhoCanSeeIt => Get(nameof(WhoCanSeeIt));

    /// <summary>"Who can see this"</summary>
    public static string WhoCanSeeThis => Get(nameof(WhoCanSeeThis));

    /// <summary>"Those words don't match. Here's the phrase again."</summary>
    public static string WordsDontMatch => Get(nameof(WordsDontMatch));

    /// <summary>"Words of the recovery phrase"</summary>
    public static string WordsOfTheRecoveryPhrase => Get(nameof(WordsOfTheRecoveryPhrase));

    /// <summary>"Write a comment"</summary>
    public static string WriteAComment => Get(nameof(WriteAComment));

    /// <summary>"Write something, or attach a file."</summary>
    public static string WriteOrAttach => Get(nameof(WriteOrAttach));

    /// <summary>"Yes, add it"</summary>
    public static string YesAddIt => Get(nameof(YesAddIt));

    /// <summary>"Yes, I trust this network"</summary>
    public static string YesITrustThisNetwork => Get(nameof(YesITrustThisNetwork));

    /// <summary>"Yes, it matches"</summary>
    public static string YesItMatches => Get(nameof(YesItMatches));

    /// <summary>"Your account is back. The devices you lost still hold its keys: revoke each one you no longer have (type your passphrase below), so nobody can post as you with it."</summary>
    public static string YourAccountIsBackTheDevices => Get(nameof(YourAccountIsBackTheDevices));

    /// <summary>"Your disk is nearly full. BitBook always leaves 1 GB free, so downloads will stop soon. Lower the disk cap or retention in Settings, or free some space."</summary>
    public static string YourDiskIsNearlyFullBitBook => Get(nameof(YourDiskIsNearlyFullBitBook));

    /// <summary>"Your feeds, settings and contacts, without keys. Restore it with your recovery phrase."</summary>
    public static string YourFeedsSettingsAndContactsWithout => Get(nameof(YourFeedsSettingsAndContactsWithout));

    /// <summary>"Your friend scans this code with BitBook. It works once, for 15 minutes."</summary>
    public static string YourFriendScansThisCodeWith => Get(nameof(YourFriendScansThisCodeWith));

    /// <summary>"Your BitBook ID"</summary>
    public static string YourBitBookId => Get(nameof(YourBitBookId));

    /// <summary>"This only says who you are: nobody can add you with it. To become friends with someone, send them an invite."</summary>
    public static string YourIdIsntAnInvite => Get(nameof(YourIdIsntAnInvite));

    /// <summary>"Your name"</summary>
    public static string YourName => Get(nameof(YourName));

    /// <summary>"Your name, as friends see it"</summary>
    public static string YourNameAsFriendsSeeIt => Get(nameof(YourNameAsFriendsSeeIt));

    /// <summary>"Your passphrase"</summary>
    public static string YourPassphrase => Get(nameof(YourPassphrase));

    /// <summary>"Your passphrase (to add, revoke or change the primary)"</summary>
    public static string YourPassphraseToAddRevokeOr => Get(nameof(YourPassphraseToAddRevokeOr));

    /// <summary>"Your recovery phrase (24 words)"</summary>
    public static string YourRecoveryPhraseToAddRevokeOr => Get(nameof(YourRecoveryPhraseToAddRevokeOr));

    /// <summary>"Your recovery phrase. Write it on paper and keep it safe: it's the only way back if you lose every device. It's shown once."</summary>
    public static string YourRecoveryPhraseWriteItOn => Get(nameof(YourRecoveryPhraseWriteItOn));

    /// <summary>"What are you adding?"</summary>
    public static string WhatAreYouAdding => Get(nameof(WhatAreYouAdding));

    /// <summary>"One of your computers"</summary>
    public static string AddAsOwn => Get(nameof(AddAsOwn));

    /// <summary>"You post and read on it, as on this one."</summary>
    public static string AddAsOwnMore => Get(nameof(AddAsOwnMore));

    /// <summary>"An always-on computer of your own"</summary>
    public static string AddAsNode => Get(nameof(AddAsNode));

    /// <summary>"A home server. It keeps and serves your posts, and can unlock by itself, so anyone who has it can read them."</summary>
    public static string AddAsNodeMore => Get(nameof(AddAsNodeMore));

    /// <summary>"{0}%"</summary>
    public static string ZoomPercent => Get(nameof(ZoomPercent));

    /// <summary>"Play"</summary>
    public static string Play => Get(nameof(Play));

    /// <summary>"Pause"</summary>
    public static string Pause => Get(nameof(Pause));

    /// <summary>"Mute"</summary>
    public static string MuteSound => Get(nameof(MuteSound));

    /// <summary>"Fullscreen"</summary>
    public static string FullscreenTitle => Get(nameof(FullscreenTitle));

    /// <summary>"Zoom in"</summary>
    public static string ZoomIn => Get(nameof(ZoomIn));

    /// <summary>"Zoom out"</summary>
    public static string ZoomOut => Get(nameof(ZoomOut));

    /// <summary>"Fit to screen"</summary>
    public static string FitToScreen => Get(nameof(FitToScreen));

    /// <summary>"Stop and close"</summary>
    public static string ClosePlayer => Get(nameof(ClosePlayer));

    /// <summary>"Position"</summary>
    public static string PlaybackPosition => Get(nameof(PlaybackPosition));

    /// <summary>"Volume"</summary>
    public static string Volume => Get(nameof(Volume));

    /// <summary>"Now playing"</summary>
    public static string NowPlaying => Get(nameof(NowPlaying));

    /// <summary>"Picture"</summary>
    public static string Picture => Get(nameof(Picture));

    /// <summary>"Plugins"</summary>
    public static string TitlePlugins => Get(nameof(TitlePlugins));

    /// <summary>"Plugins"</summary>
    public static string Plugins => Get(nameof(Plugins));

    /// <summary>"Install a plugin"</summary>
    public static string TitleInstallPlugin => Get(nameof(TitleInstallPlugin));

    /// <summary>"Install a plugin…"</summary>
    public static string InstallAPlugin => Get(nameof(InstallAPlugin));

    /// <summary>"Choose a plugin (.bbplugin)"</summary>
    public static string ChooseAPlugin => Get(nameof(ChooseAPlugin));

    /// <summary>"No plugins yet. Plugins add to BitBook, with only the permissions you give them."</summary>
    public static string NoPluginsYet => Get(nameof(NoPluginsYet));

    /// <summary>"Installed"</summary>
    public static string InstalledPlugins => Get(nameof(InstalledPlugins));

    /// <summary>"Panels"</summary>
    public static string PluginPanels => Get(nameof(PluginPanels));

    /// <summary>"Commands"</summary>
    public static string PluginCommands => Get(nameof(PluginCommands));

    /// <summary>"Waiting for {0}…"</summary>
    public static string WaitingForPlugin => Get(nameof(WaitingForPlugin));

    /// <summary>"{0} isn't running."</summary>
    public static string PluginNotRunning => Get(nameof(PluginNotRunning));

    /// <summary>"{0} sent a screen BitBook can't show: {1}"</summary>
    public static string PluginUiInvalid => Get(nameof(PluginUiInvalid));

    /// <summary>"Running"</summary>
    public static string PluginRunning => Get(nameof(PluginRunning));

    /// <summary>"Starting"</summary>
    public static string PluginStarting => Get(nameof(PluginStarting));

    /// <summary>"Turned off"</summary>
    public static string PluginTurnedOff => Get(nameof(PluginTurnedOff));

    /// <summary>"Stopped"</summary>
    public static string PluginStopped => Get(nameof(PluginStopped));

    /// <summary>"On"</summary>
    public static string PluginOn => Get(nameof(PluginOn));

    /// <summary>"{0} removed. Its data is kept in your folder's trash."</summary>
    public static string PluginRemoved => Get(nameof(PluginRemoved));

    /// <summary>"Remove plugin"</summary>
    public static string RemovePlugin => Get(nameof(RemovePlugin));

    /// <summary>"Remove this plugin? Its data moves to the trash in your BitBook folder."</summary>
    public static string RemoveThisPlugin => Get(nameof(RemoveThisPlugin));

    /// <summary>"Keep it"</summary>
    public static string KeepIt => Get(nameof(KeepIt));

    /// <summary>"Allowed: {0}"</summary>
    public static string PermissionGranted => Get(nameof(PermissionGranted));

    /// <summary>"No longer allowed: {0}"</summary>
    public static string PermissionRevoked => Get(nameof(PermissionRevoked));

    /// <summary>"It may:"</summary>
    public static string ItMay => Get(nameof(ItMay));

    /// <summary>"It asks to:"</summary>
    public static string ItAsksTo => Get(nameof(ItAsksTo));

    /// <summary>"It asks for no permissions."</summary>
    public static string NoPermissions => Get(nameof(NoPermissions));

    /// <summary>"By {0}"</summary>
    public static string ByAuthors => Get(nameof(ByAuthors));

    /// <summary>"Updates version {0}"</summary>
    public static string UpdatesVersion => Get(nameof(UpdatesVersion));

    /// <summary>"The version you have isn't signed, so nobody can tell whether this one is by the same author. …"</summary>
    public static string PluginOtherAuthorUnsignedWarning => Get(nameof(PluginOtherAuthorUnsignedWarning));

    /// <summary>"The version you have is signed by {0}. This one isn't: it may be by someone else, …"</summary>
    public static string PluginOtherAuthorWarning => Get(nameof(PluginOtherAuthorWarning));

    /// <summary>"{0} (plugin): {1}"</summary>
    public static string PluginSays => Get(nameof(PluginSays));

    /// <summary>"This plugin is unsigned: nobody vouches for who made it. Install it only if you trust where it came from."</summary>
    public static string PluginUnsignedWarning => Get(nameof(PluginUnsignedWarning));

    /// <summary>"I understand. Install it anyway."</summary>
    public static string IUnderstandInstallAnyway => Get(nameof(IUnderstandInstallAnyway));

    /// <summary>"Install"</summary>
    public static string Install => Get(nameof(Install));

    /// <summary>"{0} installed"</summary>
    public static string PluginInstalled => Get(nameof(PluginInstalled));

    /// <summary>"Signed by {0}"</summary>
    public static string SignedBy => Get(nameof(SignedBy));

    /// <summary>"Its signature doesn't verify, so it can't be installed: {0}"</summary>
    public static string SignatureInvalid => Get(nameof(SignatureInvalid));

    /// <summary>"Unsigned"</summary>
    public static string NotSigned => Get(nameof(NotSigned));

    /// <summary>"License: {0}"</summary>
    public static string License0 => Get(nameof(License0));

    /// <summary>"Package: {0}"</summary>
    public static string PackageHash0 => Get(nameof(PackageHash0));

    /// <summary>"new"</summary>
    public static string NewPermission => Get(nameof(NewPermission));

    /// <summary>"Settings"</summary>
    public static string PluginSettings => Get(nameof(PluginSettings));

    /// <summary>"via {0}"</summary>
    public static string ViaPlugin => Get(nameof(ViaPlugin));

    /// <summary>"Plugins"</summary>
    public static string PluginActions => Get(nameof(PluginActions));

    /// <summary>"From {0}"</summary>
    public static string FromPlugin => Get(nameof(FromPlugin));

    /// <summary>"A storage device: a friend's box, or a rented server"</summary>
    public static string AddAsStorage => Get(nameof(AddAsStorage));

    /// <summary>"It keeps encrypted copies of your posts and photos, and passes them to your friends while your computers are off. It can't read them. Whoever looks after it can see how much you post, and when. Private messages don't go there."</summary>
    public static string AddAsStorageMore => Get(nameof(AddAsStorageMore));

    /// <summary>"Most people can skip this. If a friend runs a relay, BitBook picks it up when you become friends."</summary>
    public static string MostPeopleCanSkipThis => Get(nameof(MostPeopleCanSkipThis));

    /// <summary>"More actions"</summary>
    public static string MoreActions => Get(nameof(MoreActions));

    /// <summary>"Add a photo"</summary>
    public static string AddAPhoto => Get(nameof(AddAPhoto));

    /// <summary>"Change photo"</summary>
    public static string ChangePhoto => Get(nameof(ChangePhoto));

    /// <summary>"Remove photo"</summary>
    public static string RemovePhoto => Get(nameof(RemovePhoto));

    /// <summary>"Choose a photo"</summary>
    public static string ChooseAPhoto => Get(nameof(ChooseAPhoto));

    /// <summary>"Photo saved. Friends see it after the next sync."</summary>
    public static string PhotoSaved => Get(nameof(PhotoSaved));

    /// <summary>"Photo removed"</summary>
    public static string PhotoRemoved => Get(nameof(PhotoRemoved));

    /// <summary>"What's new? Share it with your friends"</summary>
    public static string WhatsNewWithYou => Get(nameof(WhatsNewWithYou));

    /// <summary>"React with ❤"</summary>
    public static string ReactWithLove => Get(nameof(ReactWithLove));

    /// <summary>"Take back your ❤"</summary>
    public static string TakeBackYourHeart => Get(nameof(TakeBackYourHeart));

    /// <summary>"Comments: {0}"</summary>
    public static string CommentsCount => Get(nameof(CommentsCount));

    /// <summary>The text named <paramref name="name"/>.</summary>
    public static string Get(string name)
    {
        return Resources.GetString(name, Culture) ?? name;
    }
}
