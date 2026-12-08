window.IS_REACT_ACT_ENVIRONMENT = true;

// React Router uses the browser TextEncoder API; Jest 27's jsdom does not
// provide it even though supported browsers and the Node build runtime do.
const { TextDecoder, TextEncoder } = require('util');
global.TextEncoder = TextEncoder;
global.TextDecoder = TextDecoder;
