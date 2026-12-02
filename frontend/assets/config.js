/*
 * Site settings for this HMIS installation. Edit and save; no build step.
 * apiBase: where the ASP.NET Core API is.
 *   ''             offline test mode: no server, data stays in this browser (for testing screens on their own)
 *   'same-origin'  the API serves these pages itself (normal production set-up)
 *   'https://...'  the API runs at another address (add this site to Cors:Origins in the API settings)
 * A user can also override it per browser from the user menu > Connection settings.
 */
window.HMIS_CONFIG = {
       apiBase: 'same-origin',
  hospitalName: 'JECRC Medical College Hospital And Research Centre',
  hospitalShort: 'JMCHRC',
  defaultCountryCode: '+91',
  defaultStateCode: 'RJ',
  defaultCity: 'Jaipur',
  uhidPrefix: 'JMCHRC:'   // offline test mode only; the database issues real UHIDs
};
